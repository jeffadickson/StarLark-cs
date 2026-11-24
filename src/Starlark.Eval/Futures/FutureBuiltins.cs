using Starlark.Syntax;

namespace Starlark.Eval.Futures;

/// <summary>
/// The script-visible functions of the futures extension: <c>parallel_map</c>, <c>spawn</c>, <c>all_of</c> and, under
/// the nondeterministic flag, <c>first_of</c>. They exist only when <see cref="Dialect.EnableFutures"/> is set.
/// </summary>
internal static class FutureBuiltins
{
    /// <summary>Installs the functions on an interpreter whose dialect enables futures.</summary>
    public static void Sync(Dictionary<string, object?> universe, Interpreter interpreter, Dictionary<string, object?> installed)
    {
        // Remove what an earlier dialect added (but never a host function that replaced it), then add what this one needs.
        foreach (var (name, builtin) in installed.ToList())
        {
            if (universe.TryGetValue(name, out var current) && ReferenceEquals(current, builtin)) universe.Remove(name);
            installed.Remove(name);
        }
        var dialect = interpreter.Dialect;
        if (!dialect.EnableFutures) return;

        void Add(string name, Builtin builtin)
        {
            if (universe.ContainsKey(name)) return;   // a host function of the same name wins
            universe[name] = builtin;
            installed[name] = builtin;
        }
        Add("parallel_map", new Builtin("parallel_map", ParallelMap) { VmHandler = ParallelMapVm });
        Add("spawn", new Builtin("spawn", Spawn));
        Add("all_of", new Builtin("all_of", AllOf) { VmHandler = AllOfVm });
        if (dialect.EnableNondeterministicFutures)
        {
            Add("first_of", new Builtin("first_of", FirstOf) { VmHandler = FirstOfVm });
        }
    }

    /// <summary>The context of the script thread calling a futures function, which must not itself be a task.</summary>
    public static ExecutionContext Owner(string function)
    {
        var ctx = ExecutionContext.Current ?? throw new InvalidOperationException("No execution context");
        if (ctx.IsTask)
        {
            throw new StarlarkException($"`{function}` cannot be called from inside a task: tasks cannot start or wait for other tasks");
        }
        return ctx;
    }

    public static void CheckSameRun(StarFuture future, ExecutionContext owner)
    {
        if (!ReferenceEquals(owner.Run, future.RunOrNull))
        {
            throw new StarlarkException("A future can only be used in the run that created it");
        }
    }

    /// <summary>The run that owns the tasks and host operations of <paramref name="owner"/>, created on first use.</summary>
    internal static FutureRun RunFor(ExecutionContext owner) => RunOf(owner);

    private static FutureRun RunOf(ExecutionContext owner)
    {
        if (owner.Run is { } existing) return existing;
        var interp = owner.Interpreter;
        owner.Run = new FutureRun(interp, interp.FutureLimits, owner.Token);
        owner.OwnsRun = true;
        return owner.Run;
    }

    private static void CheckCallable(object? callee, string function, bool captureClosures)
    {
        switch (callee)
        {
            case StarFunction f when !captureClosures && Isolation.CapturesLiveFrame(f):
                throw new StarlarkException(
                    $"`{function}`: function `{f.Name}` captures variables of a function that is still running; " +
                    "define it at module level or pass the values as arguments");
            case BoundMethod { Receiver: Mutable { Frozen: false } }:
                throw new StarlarkException($"`{function}`: a method of a list, dict or set that can still change cannot run in a task: pass the values instead");
            case StarFunction or Builtin or BoundMethod:
                return;
            case ICallable:
                return;
            default:
                throw new StarlarkException($"`{function}` needs a function, got '{Types.Name(callee)}'");
        }
    }

    // ---------------------------------------------------------------- parallel_map

    private static object? ParallelMap(Interpreter interp, IReadOnlyList<object?> args, IReadOnlyList<KeyValuePair<string, object?>> kwargs)
    {
        var reader = new ArgReader("parallel_map", args, kwargs);
        var fn = reader.Required("function");
        var items = reader.Required("iterable");
        reader.Done();
        var owner = Owner("parallel_map");
        CheckCallable(fn, "parallel_map", owner.Interpreter.FutureLimits.CaptureClosures);

        int cap = owner.Interpreter.FutureLimits.MaxLiveFutures;
        // Check the size before building anything, so a huge range or a lazy source cannot exhaust memory first.
        if (items is StarRange r && r.Count > cap)
        {
            throw new ExecutionLimitException("futures", $"parallel_map over {r.Count} items exceeds the limit of {cap}");
        }
        var list = new List<object?>();
        foreach (var item in Ops.Iterate(items))
        {
            if (list.Count >= cap)
            {
                throw new ExecutionLimitException("futures", $"parallel_map over more than {cap} items exceeds the limit");
            }
            list.Add(item);
        }
        var futures = new List<StarFuture>(list.Count);
        try
        {
            foreach (var item in list) futures.Add(Start(owner, fn!, [item], [], list.Count));
            return Collect(owner, futures);
        }
        finally
        {
            foreach (var f in futures) f.Abandon(owner);
        }
    }

    // ---------------------------------------------------------------- spawn, get, all_of

    private static object? Spawn(Interpreter interp, IReadOnlyList<object?> args, IReadOnlyList<KeyValuePair<string, object?>> kwargs)
    {
        if (args.Count == 0) throw new StarlarkException("Missing parameter `function` for call to `spawn`");
        var owner = Owner("spawn");
        var fn = args[0];
        CheckCallable(fn, "spawn", owner.Interpreter.FutureLimits.CaptureClosures);
        return Start(owner, fn!, args.Skip(1).ToList(), kwargs.ToList(), 1);
    }

    private static object? AllOf(Interpreter interp, IReadOnlyList<object?> args, IReadOnlyList<KeyValuePair<string, object?>> kwargs)
    {
        var reader = new ArgReader("all_of", args, kwargs);
        var list = reader.Required("futures");
        reader.Done();
        var owner = Owner("all_of");
        var futures = new List<StarFuture>();
        foreach (var x in Ops.Iterate(list))
        {
            futures.Add(x as StarFuture ?? throw new StarlarkException($"`all_of` needs futures, got '{Types.Name(x)}'"));
        }
        if (futures.Count > owner.Interpreter.FutureLimits.MaxLiveFutures)
        {
            throw new ExecutionLimitException("futures", $"all_of over {futures.Count} futures exceeds the limit of {owner.Interpreter.FutureLimits.MaxLiveFutures}");
        }
        foreach (var f in futures) CheckSameRun(f, owner);
        return Collect(owner, futures);
    }

    private static object? FirstOf(Interpreter interp, IReadOnlyList<object?> args, IReadOnlyList<KeyValuePair<string, object?>> kwargs)
    {
        var reader = new ArgReader("first_of", args, kwargs);
        var list = reader.Required("futures");
        reader.Done();
        var owner = Owner("first_of");
        owner.Charge(100);
        var futures = new List<StarFuture>();
        foreach (var x in Ops.Iterate(list))
        {
            futures.Add(x as StarFuture ?? throw new StarlarkException($"`first_of` needs futures, got '{Types.Name(x)}'"));
        }
        if (futures.Count == 0) throw new StarlarkException("`first_of` needs at least one future");
        foreach (var f in futures) CheckSameRun(f, owner);

        if (futures[0].Run.IsCooperative && !futures.Any(f => f.IsDone))
        {
            futures[0].Run.DrainCooperativeSync(futures[0]);
        }
        var any = Task.WhenAny(futures.Select(f => f.Completion));
        if (!ExecutionContext.WaitUntilDeadline(any, owner.DeadlineTicks, owner.Token))
        {
            throw new ExecutionLimitException("time", $"Script exceeded the time limit of {owner.Interpreter.Timeout}");
        }
        int index = futures.FindIndex(f => f.IsDone);
        var winner = futures[index];
        winner.Join(owner);
        return new StarTuple([new System.Numerics.BigInteger(index), winner.Result()]);
    }

    // ---------------------------------------------------------------- shared machinery

    private static StarFuture Start(ExecutionContext owner, object fn, IReadOnlyList<object?> args,
        IReadOnlyList<KeyValuePair<string, object?>> kwargs, int taskCount)
    {
        owner.Interpreter.FreezeUniverse();
        var run = RunOf(owner);
        bool captureClosures = owner.Interpreter.FutureLimits.CaptureClosures;
        // Copy the arguments on the spawning thread, before the task can run, so the caller keeps its values.
        Dictionary<object, object?> seen = [with(ReferenceEqualityComparer.Instance)];
        var copiedArgs = args.Select(a => Isolation.Copy(a, seen, captureClosures: captureClosures)).ToList();
        var copiedKwargs = kwargs.Select(kv => new KeyValuePair<string, object?>(kv.Key, Isolation.Copy(kv.Value, seen, captureClosures: captureClosures))).ToList();

        var interp = owner.Interpreter;
        // A function runs against a private frozen snapshot of the globals (and, when enabled, captured locals) it reads.
        object callee = fn is StarFunction sf ? Isolation.Snapshot(sf, [with(ReferenceEqualityComparer.Instance)], captureClosures) : fn;
        var future = run.Start(() => interp.CallValue(callee, copiedArgs, copiedKwargs), owner, taskCount);
        future.Serial = owner.Spawned.Count;
        owner.Spawned.Add(future);
        return future;
    }

    /// <summary>
    /// Waits for every future and settles them in order. If any failed, the error of the lowest-index failure is raised
    /// after all of them have finished, so the outcome does not depend on which task happened to fail first.
    /// </summary>
    private static List<object?> CollectAll(ExecutionContext owner, IReadOnlyList<StarFuture> futures, out Exception? firstError)
    {
        foreach (var f in futures) f.Wait(owner);
        // If the run failed on a limit, report that and print nothing from tasks: how far each got depends on scheduling.
        if (futures.Count > 0 && futures[0].Run.LimitFailure is { } failure) throw StarFuture.Fresh(failure);
        List<object?> results = [with(capacity: futures.Count)];
        firstError = null;
        foreach (var f in futures)
        {
            f.Join(owner);
            if (f.Error is { } e && firstError is null) firstError = e;
            results.Add(f.Error is null ? f.PeekResult : null);
        }
        return results;
    }

    private static object? Collect(ExecutionContext owner, IReadOnlyList<StarFuture> futures)
    {
        var results = CollectAll(owner, futures, out var error);
        var limit = futures.Select(f => f.Run.LimitFailure).FirstOrDefault(x => x is not null);
        if (limit is not null) throw StarFuture.Fresh(limit);
        if (error is not null) throw StarFuture.Fresh(error);
        return new StarList(results);
    }

    /// <summary>Called when a function returns: futures it started and did not collect must not escape it.</summary>
    public static void CheckCallCollected(ExecutionContext owner, int startedBefore)
    {
        if (owner.Spawned.Count <= startedBefore) return;
        int n = owner.Spawned.Count - startedBefore;
        foreach (var f in owner.Spawned.Skip(startedBefore).ToList()) f.Abandon(owner);
        throw new StarlarkException($"{n} future(s) started in this function were not collected before it returned: call get() or all_of() first");
    }

    /// <summary>Called when a call or module ends: any future it started but did not collect is an error.</summary>
    public static void CheckAllCollected(ExecutionContext owner)
    {
        if (owner.Spawned.Count == 0) return;
        int n = owner.Spawned.Count;
        foreach (var f in owner.Spawned.ToList()) f.Abandon(owner);
        throw new StarlarkException($"{n} future(s) were started but never collected: call get() or all_of() before the call ends");
    }

    // ---------------------------------------------------------------- VM async suspension handlers

    private static Vm.BuiltinOutcome ParallelMapVm(Interpreter interp, ExecutionContext ctx, bool allowAsync,
        IReadOnlyList<object?> args, IReadOnlyList<KeyValuePair<string, object?>> kwargs)
    {
        if (!allowAsync) return new Vm.ValueResult(Vm.StarVal.FromObject(ParallelMap(interp, args, kwargs)));
        var reader = new ArgReader("parallel_map", args, kwargs);
        var fn = reader.Required("function");
        var items = reader.Required("iterable");
        reader.Done();
        var owner = Owner("parallel_map");
        CheckCallable(fn, "parallel_map", owner.Interpreter.FutureLimits.CaptureClosures);

        int cap = owner.Interpreter.FutureLimits.MaxLiveFutures;
        if (items is StarRange r && r.Count > cap)
        {
            throw new ExecutionLimitException("futures", $"parallel_map over {r.Count} items exceeds the limit of {cap}");
        }
        var list = new List<object?>();
        foreach (var item in Ops.Iterate(items))
        {
            if (list.Count >= cap)
            {
                throw new ExecutionLimitException("futures", $"parallel_map over more than {cap} items exceeds the limit");
            }
            list.Add(item);
        }
        List<StarFuture> futures = [with(capacity: list.Count)];
        try
        {
            foreach (var item in list) futures.Add(Start(owner, fn!, [item], [], list.Count));
        }
        catch
        {
            foreach (var f in futures) f.Abandon(owner);
            throw;
        }
        return CollectVm(owner, futures, abandonOnFinally: true);
    }

    private static Vm.BuiltinOutcome AllOfVm(Interpreter interp, ExecutionContext ctx, bool allowAsync,
        IReadOnlyList<object?> args, IReadOnlyList<KeyValuePair<string, object?>> kwargs)
    {
        if (!allowAsync) return new Vm.ValueResult(Vm.StarVal.FromObject(AllOf(interp, args, kwargs)));
        var reader = new ArgReader("all_of", args, kwargs);
        var list = reader.Required("futures");
        reader.Done();
        var owner = Owner("all_of");
        var futures = new List<StarFuture>();
        foreach (var x in Ops.Iterate(list))
        {
            futures.Add(x as StarFuture ?? throw new StarlarkException($"`all_of` needs futures, got '{Types.Name(x)}'"));
        }
        if (futures.Count > owner.Interpreter.FutureLimits.MaxLiveFutures)
        {
            throw new ExecutionLimitException("futures", $"all_of over {futures.Count} futures exceeds the limit of {owner.Interpreter.FutureLimits.MaxLiveFutures}");
        }
        foreach (var f in futures) CheckSameRun(f, owner);
        return CollectVm(owner, futures, abandonOnFinally: false);
    }

    private static Vm.BuiltinOutcome CollectVm(ExecutionContext owner, List<StarFuture> futures, bool abandonOnFinally)
    {
        bool needsWait = futures.Any(f => !f.IsDone) && !(futures.Count > 0 && futures[0].Run.LimitFailure is not null);
        if (!needsWait)
        {
            try
            {
                return new Vm.ValueResult(Vm.StarVal.FromObject(Collect(owner, futures)));
            }
            finally
            {
                if (abandonOnFinally) foreach (var f in futures) f.Abandon(owner);
            }
        }
        var whenAll = futures.Count > 0 && futures[0].Run.IsCooperative
            ? Task.WhenAll(futures[0].Run.DrainCooperativeAsync(), Task.WhenAll(futures.Select(f => f.Completion)))
            : Task.WhenAll(futures.Select(f => f.Completion));
        return new Vm.AwaitTaskRequest(whenAll, () =>
        {
            try
            {
                return new Vm.ValueResult(Vm.StarVal.FromObject(Collect(owner, futures)));
            }
            finally
            {
                if (abandonOnFinally) foreach (var f in futures) f.Abandon(owner);
            }
        });
    }

    private static Vm.BuiltinOutcome FirstOfVm(Interpreter interp, ExecutionContext ctx, bool allowAsync,
        IReadOnlyList<object?> args, IReadOnlyList<KeyValuePair<string, object?>> kwargs)
    {
        if (!allowAsync) return new Vm.ValueResult(Vm.StarVal.FromObject(FirstOf(interp, args, kwargs)));
        var reader = new ArgReader("first_of", args, kwargs);
        var list = reader.Required("futures");
        reader.Done();
        var owner = Owner("first_of");
        owner.Charge(100);
        var futures = new List<StarFuture>();
        foreach (var x in Ops.Iterate(list))
        {
            futures.Add(x as StarFuture ?? throw new StarlarkException($"`first_of` needs futures, got '{Types.Name(x)}'"));
        }
        if (futures.Count == 0) throw new StarlarkException("`first_of` needs at least one future");
        foreach (var f in futures) CheckSameRun(f, owner);

        Vm.BuiltinOutcome FinishFirst()
        {
            int index = futures.FindIndex(f => f.IsDone);
            var winner = futures[index];
            winner.Join(owner);
            return new Vm.ValueResult(Vm.StarVal.FromRef(new StarTuple([new System.Numerics.BigInteger(index), winner.Result()])));
        }

        if (futures.Any(f => f.IsDone)) return FinishFirst();
        var whenAny = futures[0].Run.IsCooperative
            ? Task.WhenAll(futures[0].Run.DrainCooperativeAsync(futures[0]), Task.WhenAny(futures.Select(f => f.Completion)))
            : (Task)Task.WhenAny(futures.Select(f => f.Completion));
        return new Vm.AwaitTaskRequest(whenAny, FinishFirst);
    }
}
