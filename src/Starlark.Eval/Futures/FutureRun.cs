using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Starlark.Syntax;

namespace Starlark.Eval.Futures;

/// <summary>Limits for the tasks of one run. The defaults are the "untrusted host" profile of the design.</summary>
public sealed record FutureLimits
{
    /// <summary>Tasks running at once. The scheduler never blocks the spawning script when this is reached; extra tasks queue.</summary>
    public int MaxConcurrency { get; init; } = 4;

    /// <summary>Total tasks one run may start.</summary>
    public int MaxSpawns { get; init; } = 10_000;

    /// <summary>Futures that have been started but not yet collected.</summary>
    public int MaxLiveFutures { get; init; } = 1_000;

    /// <summary>Steps charged to the spawner for each task started.</summary>
    public int SpawnStepCost { get; init; } = 1_000;

    /// <summary>
    /// Host operations a script may have in flight at once, started with a function registered <c>asFuture</c>. Starting
    /// one more fails with <see cref="ExecutionLimitException"/> (limit "host-operations").
    /// </summary>
    public int MaxHostOperations { get; init; } = 8;

    /// <summary>Steps charged for each call to a host function that returns a task.</summary>
    public int HostCallStepCost { get; init; } = 100;

    /// <summary>The most worker threads one run may ever create, whatever <see cref="MaxConcurrency"/> says.</summary>
    public const int MaxWorkersCeiling = 64;

    /// <summary>
    /// The deepest call chain a task may reach (100), counting the calls of the code that started it as well as its own.
    /// A worker has a large stack but an inline task (<see cref="RunInline"/>) runs on the spawner's, so without a common cap
    /// a deeply recursive task could succeed with threads and fail inline. Past it the task fails with "Task call depth
    /// exceeded" in both modes, provided the thread running the script has the usual 1 MB of stack (a much smaller one can
    /// still run out first when tasks run inline). <see cref="Interpreter.MaxCallDepth"/> applies too, if it is lower.
    /// </summary>
    public const int MaxTaskCallDepth = 100;

    /// <summary>
    /// The most bytes all the tasks of one run may hold in printed-but-not-yet-collected output (default 16 MB, counted as
    /// UTF-16). Past it the printing task fails with <see cref="ExecutionLimitException"/> (limit "memory"), which ends the
    /// run. Each task is also held to 8 MB on its own.
    /// </summary>
    public long MaxBufferedOutputBytes { get; init; } = 16 * 1024 * 1024;

    /// <summary>How long a run waits for tasks to stop when it ends.</summary>
    public TimeSpan GracePeriod { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Run each task to completion on the spawning thread, at the moment it is started, instead of on worker threads. The
    /// results, errors and printed output are the same either way, because a task never sees the spawner's variables and its
    /// output is joined in program order; only the wall-clock overlap is lost. <c>null</c> (the default) chooses automatically:
    /// inline on platforms that cannot start threads (browser WebAssembly and WASI), worker threads everywhere else.
    /// Only script tasks are affected: a host function registered <c>asFuture</c> still returns a future at once, and its
    /// task runs on the host's own scheduler, so several host operations still overlap in inline mode.
    /// </summary>
    public bool? RunInline { get; init; }

    /// <summary>
    /// Queue script tasks for cooperative single-threaded execution without spawning OS worker threads.
    /// Under <see cref="Interpreter.ExecuteAsync(string, string)"/>, tasks execute when collected (<c>get()</c>, <c>all_of()</c>,
    /// <c>first_of()</c>, <c>parallel_map()</c>), yielding via <see cref="Task.Yield"/> between tasks so single-threaded
    /// <see cref="SynchronizationContext"/> hosts (UI threads, Blazor WebAssembly) stay responsive.
    /// </summary>
    public bool RunCooperative { get; init; }

    /// <summary>
    /// Allow functions and lambdas that capture variables from an enclosing function frame to be passed to
    /// <c>spawn</c> and <c>parallel_map</c> by taking a private, frozen deep-copy snapshot of each captured variable at
    /// spawn time. Off by default (matching the strict <c>FUT-ISO-002</c> isolation rule); when enabled, captured values
    /// are deep-copied and frozen just like explicit arguments, so tasks still share no mutable state with the spawner.
    /// </summary>
    public bool CaptureClosures { get; init; }

    /// <summary>True when this platform cannot start threads, so tasks must run inline.</summary>
    public static bool ThreadsUnavailable => OperatingSystem.IsBrowser() || OperatingSystem.IsWasi();
}

/// <summary>What happened in a run, for the host.</summary>
public sealed record RunStats(long Spawns, int PeakLiveFutures, int PeakConcurrency, int LeakedTasks,
    long HostCalls = 0, int PeakHostOperations = 0, long Steps = 0);

/// <summary>
/// The tasks of one top-level run: owns the scheduler, the live-future registry, the counters and the shutdown
/// protocol. Created lazily by the first <c>spawn</c> or <c>parallel_map</c> and disposed when the run ends.
/// </summary>
internal sealed class FutureRun : IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<StarFuture> _live = [];
    private readonly CancellationTokenSource _cts;
    private readonly CancellationToken _token;
    private readonly List<Thread> _workers = [];
    private readonly int _maxWorkers;
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Queue<Action> _cooperativeQueue = new();
    private int _disposed;
    private bool _closing;
    private long _spawns;
    private int _peakLive;
    private int _running;
    private int _peakRunning;
    private int _leaked;
    private int _hostInFlight;
    private int _peakHostInFlight;
    private long _hostCalls;

    public FutureRun(Interpreter interpreter, FutureLimits limits, CancellationToken parent)
    {
        Interpreter = interpreter;
        Limits = limits;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(parent);
        _token = _cts.Token;   // read once: the source is disposed at teardown, but a late worker must never touch it
        // A dedicated, bounded set of threads, started on demand: script tasks never use the shared thread pool, so a
        // blocked task cannot starve the host, and tasks queue (rather than block the spawner) when every worker is busy.
        _maxWorkers = Math.Clamp(limits.MaxConcurrency, 1, FutureLimits.MaxWorkersCeiling);
        _cooperative = limits.RunCooperative;
        _inline = !_cooperative && (limits.RunInline ?? FutureLimits.ThreadsUnavailable);
    }

    /// <summary>True if tasks run eagerly on the spawning thread (see <see cref="FutureLimits.RunInline"/>).</summary>
    private readonly bool _inline;

    /// <summary>True if tasks run cooperatively on the caller's thread without OS worker threads.</summary>
    private readonly bool _cooperative;

    public bool IsCooperative => _cooperative;

    /// <summary>Runs queued cooperative tasks synchronously on the current thread until <paramref name="target"/> completes (or queue empties).</summary>
    public void DrainCooperativeSync(StarFuture? target = null)
    {
        while (target is null || !target.IsDone)
        {
            Action? work;
            lock (_gate)
            {
                if (_cooperativeQueue.Count == 0) break;
                work = _cooperativeQueue.Dequeue();
            }
            work();
        }
    }

    /// <summary>Runs queued cooperative tasks on the caller's scheduler, yielding between tasks so UI/WASM threads stay responsive.</summary>
    public async Task DrainCooperativeAsync(StarFuture? target = null)
    {
        while (target is null || !target.IsDone)
        {
            Action? work;
            lock (_gate)
            {
                if (_cooperativeQueue.Count == 0) break;
                work = _cooperativeQueue.Dequeue();
            }
            await Task.Yield();
            work();
        }
    }

    private void EnsureWorker()
    {
        lock (_gate)
        {
            if (_closing) return;
            // Idle workers are those not currently running a task. Queued work with no idle worker to take it needs a
            // new thread (up to the cap); otherwise a task behind a long-running one would never start.
            int idle = _workers.Count - Volatile.Read(ref _running);
            if (_workers.Count >= _maxWorkers || _queue.Count <= idle) return;
            // Tree-walker tasks recurse on the C# stack and need 16 MB; bytecode VM tasks use heap frames, so 1 MB suffices.
            int stackSize = Interpreter.Engine == Engine.Bytecode ? 1024 * 1024 : 16 * 1024 * 1024;
            var thread = new Thread(WorkerLoop, stackSize) { IsBackground = true, Name = "starlark-task-" + _workers.Count };
            _workers.Add(thread);
            thread.Start();
        }
    }

    public Interpreter Interpreter { get; }
    public FutureLimits Limits { get; }
    public CancellationToken Token => _token;

    public RunStats Stats
    {
        get
        {
            lock (_gate) return new RunStats(_spawns, _peakLive, _peakRunning, _leaked, _hostCalls, _peakHostInFlight);
        }
    }

    private void WorkerLoop()
    {
        // Nothing may escape this loop: an unhandled exception on a non-pool thread ends the whole process.
        try
        {
            foreach (var work in _queue.GetConsumingEnumerable())
            {
                try
                {
                    work();
                }
                catch (Exception)
                {
                    // RunTask completes the future itself, even when a bug throws (its finally guarantees an outcome),
                    // so no waiter is left blocked; the loop must survive to serve the next task.
                }
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Starts <paramref name="body"/> as a task. The caller has already deep-copied the arguments. The spawner is
    /// charged <see cref="FutureLimits.SpawnStepCost"/> steps.
    /// </summary>
    public StarFuture Start(Func<object?> body, ExecutionContext parent, int taskCount)
    {
        StarFuture future;
        lock (_gate)
        {
            // Once a task has ended the run on a limit, starting another reports that limit (in both modes), rather than
            // queuing a task that would only be cancelled.
            if (_limitFailure is { } failure) throw StarFuture.Fresh(failure);
            if (_closing) throw new StarlarkException("The run is ending: no more tasks can be started");
            if (_spawns >= Limits.MaxSpawns)
            {
                throw new ExecutionLimitException("tasks", $"Script started more than {Limits.MaxSpawns} tasks");
            }
            if (_live.Count >= Limits.MaxLiveFutures)
            {
                throw new ExecutionLimitException("futures", $"Script has more than {Limits.MaxLiveFutures} uncollected futures");
            }
            _spawns++;
            future = new StarFuture(this);
            _live.Add(future);
            _peakLive = Math.Max(_peakLive, _live.Count);
        }
        parent.Charge(Limits.SpawnStepCost);

        // Each task gets a deterministic slice of what the spawner has left, and its own copy of the run state.
        long slice = taskCount > 1 ? parent.SliceFor(taskCount) : parent.SliceForSpawn(Limits.MaxLiveFutures);
        var context = parent.ForTask(slice, _token);
        future.Context = context;
        future.Slice = slice;
        if (_cooperative)
        {
            lock (_gate) _cooperativeQueue.Enqueue(() => RunTask(future, context, body));
            return future;
        }
        if (_inline)
        {
            // No worker threads: run the task now, on this thread. It has its own execution context, which RunTask enters
            // and leaves, so the spawner's context is restored afterwards exactly as it was.
            RunTask(future, context, body);
            return future;
        }
        try
        {
            _queue.Add(() => RunTask(future, context, body));
        }
        catch (InvalidOperationException)
        {
            future.Complete(null, LimitFailure ?? new OperationCanceledException(_token));
            return future;
        }
        EnsureWorker();
        return future;
    }

    private void RunTask(StarFuture future, ExecutionContext context, Func<object?> body)
    {
        int now = Interlocked.Increment(ref _running);
        lock (_gate) _peakRunning = Math.Max(_peakRunning, now);
        try
        {
            if (_token.IsCancellationRequested)
            {
                future.Complete(null, LimitFailure ?? new OperationCanceledException(_token));
                return;
            }
            try
            {
                using var scope = ExecutionContext.Enter(context);
                future.Complete(Isolation.FreezeResult(body()), null);
            }
            catch (Exception e)
            {
                future.Complete(null, e);
                // A limit in any task ends the whole run, whether or not the script collects this future. A task's own
                // cancellation (for example a host call timing out) only counts when it is the run being cancelled.
                if (e is ExecutionLimitException || (e is OperationCanceledException && _token.IsCancellationRequested)) Fail(e);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _running);
            // A bug above (in Complete or its bookkeeping) must not leave a waiter blocked until the deadline.
            if (!future.IsDone) future.Complete(null, new StarlarkException("Internal error: a task ended without a result"));
        }
    }

    private Exception? _limitFailure;

    private void Fail(Exception e)
    {
        lock (_gate) _limitFailure ??= e;
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The run was torn down while this worker was still finishing: nothing is left to cancel.
        }
    }

    /// <summary>The limit or cancellation that ended the run, if a task caused one.</summary>
    public Exception? LimitFailure
    {
        get
        {
            lock (_gate) return _limitFailure;
        }
    }

    private long _bufferedOutput;

    /// <summary>
    /// Counts <paramref name="bytes"/> of output a task printed and holds until it is collected; throws
    /// <see cref="ExecutionLimitException"/> ("memory") if all tasks together would hold more than
    /// <see cref="FutureLimits.MaxBufferedOutputBytes"/> of this run's limits.
    /// </summary>
    public void BufferOutput(long bytes)
    {
        if (Interlocked.Add(ref _bufferedOutput, bytes) > Limits.MaxBufferedOutputBytes)
        {
            Interlocked.Add(ref _bufferedOutput, -bytes);
            throw new ExecutionLimitException("memory", $"Tasks printed more than {Limits.MaxBufferedOutputBytes} bytes that have not been collected yet");
        }
    }

    /// <summary>Gives back output bytes once the task holding them has been collected (or abandoned).</summary>
    public void ReleaseOutput(long bytes) => Interlocked.Add(ref _bufferedOutput, -bytes);

    /// <summary>Counts a call to a host function that returned a task.</summary>
    public void NoteHostCall()
    {
        lock (_gate) _hostCalls++;
    }

    /// <summary>Reserves one of the in-flight host operation slots, or fails with a limit error.</summary>
    public void ReserveHostOperation()
    {
        lock (_gate)
        {
            if (_closing) throw new StarlarkException("The run is ending: no more host operations can be started");
            int cap = Math.Max(1, Limits.MaxHostOperations);
            if (_hostInFlight >= cap)
            {
                throw new ExecutionLimitException("host-operations", $"Script has more than {cap} host operations in flight");
            }
            if (_live.Count >= Limits.MaxLiveFutures)
            {
                throw new ExecutionLimitException("futures", $"Script has more than {Limits.MaxLiveFutures} uncollected futures");
            }
            _hostInFlight++;
            _peakHostInFlight = Math.Max(_peakHostInFlight, _hostInFlight);
        }
    }

    /// <summary>Gives back a slot reserved with <see cref="ReserveHostOperation"/>.</summary>
    public void ReleaseHostOperation()
    {
        lock (_gate) _hostInFlight--;
    }

    /// <summary>
    /// Wraps a host task in a future the script can collect. The slot reserved for it is released when the task ends.
    /// The result is converted and frozen on the completing thread, so it can safely cross to the script.
    /// </summary>
    /// <remarks>
    /// <paramref name="convert"/> gets the run's token, cancelled when the run ends, so converting a huge or endless
    /// result stops with the run. A task cancelled while the run was not is reported as
    /// <c>Host function `name` was cancelled</c>, the same as a direct call.
    /// </remarks>
    public StarFuture StartHostFuture(Task task, Func<CancellationToken, object?> convert, ExecutionContext owner, string function)
    {
        StarFuture future;
        lock (_gate)
        {
            future = new StarFuture(this);
            _live.Add(future);
            _peakLive = Math.Max(_peakLive, _live.Count);
        }
        future.Serial = owner.Spawned.Count;
        owner.Spawned.Add(future);
        task.ContinueWith(t =>
        {
            try
            {
                if (t.IsCanceled || (t.IsFaulted && t.Exception!.GetBaseException() is OperationCanceledException))
                {
                    future.Complete(null, Cancelled(function));
                }
                else if (t.IsFaulted)
                {
                    future.Complete(null, Interop.HostFailure(t.Exception!.GetBaseException(), function));
                }
                else
                {
                    future.Complete(Isolation.FreezeResult(convert(_token)), null);
                }
            }
            catch (OperationCanceledException)
            {
                future.Complete(null, Cancelled(function));
            }
            catch (Exception e)
            {
                future.Complete(null, Interop.HostFailure(e, function));
            }
            finally
            {
                ReleaseHostOperation();
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return future;
    }

    /// <summary>The error for a host task that was cancelled: the run's cancellation if the run was, else a script error.</summary>
    private Exception Cancelled(string function) => _token.IsCancellationRequested
        ? new OperationCanceledException(_token)
        : new StarlarkException($"Host function `{function}` was cancelled");

    /// <summary>Marks a future as collected, so it no longer counts against the live-future cap.</summary>
    public void Collected(StarFuture future)
    {
        lock (_gate) _live.Remove(future);
    }

    /// <summary>Futures not yet collected.</summary>
    public IReadOnlyList<StarFuture> Live
    {
        get
        {
            lock (_gate) return _live.ToList();
        }
    }

    /// <summary>
    /// Ends the run: refuses new tasks, cancels the rest, waits up to the grace period for them to stop, and observes
    /// every fault so none surfaces later as an unobserved task exception.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        List<StarFuture> pending;
        Thread[] workers;
        lock (_gate)
        {
            _closing = true;
            pending = _live.ToList();
            workers = _workers.ToArray();
        }
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        _queue.CompleteAdding();
        long graceTicks = (long)(Math.Min(Limits.GracePeriod.TotalSeconds, 3600) * System.Diagnostics.Stopwatch.Frequency);
        long deadline = System.Diagnostics.Stopwatch.GetTimestamp() + graceTicks;
        int stuck = 0;
        foreach (var w in workers)
        {
            long left = deadline - System.Diagnostics.Stopwatch.GetTimestamp();
            var span = TimeSpan.FromSeconds(Math.Max(0, (double)left / System.Diagnostics.Stopwatch.Frequency));
            if (!w.Join(span) && w.IsAlive) stuck++;
        }
        lock (_gate) _leaked = stuck;
        foreach (var f in pending) f.Observe();
        // A worker that did not stop still holds the token source and the queue: leave them for it, and let the
        // finalizer reclaim them once it ends, rather than pulling them out from under it.
        if (stuck == 0)
        {
            _cts.Dispose();
            _queue.Dispose();
        }
    }
}
