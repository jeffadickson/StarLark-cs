using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using Starlark.Syntax;

namespace Starlark.Eval;

/// <summary>A lexical scope: a module, a function call, or a comprehension.</summary>
internal sealed class Frame(Frame? parent, HashSet<string> locals, bool isModule)
{
    /// <summary>The frame this one is nested in, or null for a module frame.</summary>
    public Frame? Parent { get; } = parent;

    /// <summary>Every name bound in this block (known statically). A name in here but not in <see cref="Vars"/> is unassigned.</summary>
    public HashSet<string> Locals { get; } = locals;

    public bool IsModule { get; } = isModule;
    public Dictionary<string, object?> Vars { get; } = [];
    public object? ReturnValue { get; set; }

    /// <summary>
    /// Set when a module frame has finished executing and been frozen. A sealed frame is never written again, so it can
    /// be read from any thread.
    /// </summary>
    public volatile bool Sealed;
}

/// <summary>An executed module: its global variables, frozen.</summary>
public sealed class Module(Dictionary<string, object?> globals)
{
    public IReadOnlyDictionary<string, object?> Globals => globals;
    public bool TryGet(string name, out object? value) => globals.TryGetValue(name, out value);
}

/// <summary>Execution engine used by <see cref="Interpreter"/>.</summary>
public enum Engine
{
    /// <summary>Reference AST tree-walking interpreter.</summary>
    TreeWalker,

    /// <summary>Heap-frame bytecode VM with constant C# stack depth and unboxed <c>StarVal</c> evaluation.</summary>
    Bytecode,
}

/// <summary>A function defined with <c>def</c> or <c>lambda</c>.</summary>
public sealed class StarFunction : ICallable
{
    private bool _frozen;

    internal StarFunction(string name, object decl, DefParams parms, Stmt? body, Expr? lambdaBody, object?[] defaults,
        Frame closure, HashSet<string> locals, Interpreter owner, CodeMap codemap)
    {
        Name = name;
        Decl = decl;
        Params = parms;
        Body = body;
        LambdaBody = lambdaBody;
        Defaults = defaults;
        Closure = closure;
        Locals = locals;
        Owner = owner;
        CodeMap = codemap;
    }

    internal StarFunction(Vm.CodeObject code, Vm.StarVal[] valDefaults, Vm.StarVal[] moduleGlobals, Vm.VmCell[]? freeVars, Interpreter owner)
    {
        Name = code.Name;
        Decl = code.Decl;
        Params = code.Params!;
        Defaults = [];
        ValDefaults = valDefaults;
        Code = code;
        ModuleGlobals = moduleGlobals;
        FreeVars = freeVars;
        Owner = owner;
        CodeMap = code.CodeMap;
        Closure = null!;
        Locals = null!;
    }

    public string Name { get; }
    public string TypeName => "function";

    /// <summary>The syntax node this function was created from; used to detect recursion.</summary>
    internal object Decl { get; }

    internal DefParams Params { get; }

    /// <summary>Annotation per parameter (null where unannotated); null if the function has no annotations at all.</summary>
    internal Ty?[]? ParamTypes { get; init; }

    internal Ty? ReturnType { get; init; }

    /// <summary>The signature as <c>def(x: int, y) -&gt; str</c>, for diagnostics.</summary>
    public string Signature =>
        "def(" + string.Join(", ", Params.Params.Select((p, i) =>
            p.Ident.Name + (ParamTypes?[i] is { } t ? ": " + t : ""))) + ")" + (ReturnType is { } r ? " -> " + r : "");

    internal Stmt? Body { get; }
    internal Expr? LambdaBody { get; }
    internal object?[] Defaults { get; }
    internal Vm.StarVal[]? ValDefaults { get; }
    internal Frame Closure { get; }
    internal HashSet<string> Locals { get; }
    internal Vm.CodeObject? Code { get; }
    internal Vm.StarVal[]? ModuleGlobals { get; }
    internal Vm.VmCell[]? FreeVars { get; }
    internal Interpreter Owner { get; }
    internal CodeMap CodeMap { get; }
    internal bool IsTaskSafeFrozen { get; set; }

    public object? Call(Interpreter interp, IReadOnlyList<object?> args, IReadOnlyList<KeyValuePair<string, object?>> kwargs) =>
        Owner.CallFromAnywhere(this, args, kwargs);

    /// <summary>
    /// A copy of this function bound to a different closure frame, with its parameter defaults copied through
    /// <paramref name="copyDefault"/>. Used to give a task a function that shares nothing with the running module.
    /// </summary>
    internal StarFunction WithClosure(Frame closure, Func<object?, object?> copyDefault) =>
        new(Name, Decl, Params, Body, LambdaBody, Defaults.Select(copyDefault).ToArray(), closure, Locals, Owner, CodeMap)
        {
            ParamTypes = ParamTypes,
            ReturnType = ReturnType,
        };

    /// <summary>VM counterpart of <see cref="WithClosure"/>: swaps the function's module globals array to a private snapshot.</summary>
    internal StarFunction WithVmGlobals(Vm.StarVal[] globals, Func<object?, object?> copyDefault) =>
        WithVmGlobalsAndFreeVars(globals, FreeVars, copyDefault);

    /// <summary>VM snapshot helper that swaps both the module globals array and captured closure cells.</summary>
    internal StarFunction WithVmGlobalsAndFreeVars(Vm.StarVal[] globals, Vm.VmCell[]? freeVars, Func<object?, object?> copyDefault)
    {
        var src = ValDefaults!;
        var dst = src.Length == 0 ? [] : new Vm.StarVal[src.Length];
        for (int i = 0; i < src.Length; i++)
        {
            dst[i] = src[i].IsUnassigned ? default : Vm.StarVal.FromObject(copyDefault(src[i].ToObject()));
        }
        return new StarFunction(Code!, dst, globals, freeVars, Owner)
        {
            ParamTypes = ParamTypes,
            ReturnType = ReturnType,
        };
    }

    /// <summary>The frame at the end of the closure chain: the module the function was defined in.</summary>
    internal Frame ModuleFrame
    {
        get
        {
            var f = Closure;
            while (f.Parent is not null) f = f.Parent;
            return f;
        }
    }

    /// <summary>Functions waiting to be frozen by the outermost <see cref="FreezeContents"/> running on this thread, or null if none is.</summary>
    [ThreadStatic] private static Queue<StarFunction>? _freezeQueue;

    /// <summary>Freezing a function freezes its parameter defaults and the variables it captured.</summary>
    /// <remarks>
    /// A function reached while another is being frozen is queued and frozen by the outermost call before it returns, rather
    /// than recursively: a chain of thousands of functions (f1 reads f0, f2 reads f1, ...) would otherwise recurse once per
    /// function and overflow the stack.
    /// </remarks>
    internal void FreezeContents()
    {
        if (_frozen) return;
        _frozen = true;
        if (_freezeQueue is { } queue)
        {
            queue.Enqueue(this);
            return;
        }
        _freezeQueue = queue = new Queue<StarFunction>();
        HashSet<object>? frozenArrays = null;
        try
        {
            queue.Enqueue(this);
            while (queue.Count > 0)
            {
                var fn = queue.Dequeue();
                if (fn.ValDefaults is { } vdefs)
                {
                    foreach (var d in vdefs)
                    {
                        if (!d.IsUnassigned && d.Ref is not null) Freezer.Freeze(d.Ref);
                    }
                }
                else
                {
                    foreach (var d in fn.Defaults) Freezer.Freeze(d);
                }
                if (fn.Code is not null)
                {
                    if (fn.FreeVars is { } fvs)
                    {
                        foreach (var cell in fvs)
                        {
                            if (!cell.Value.IsUnassigned && cell.Value.Ref is not null) Freezer.Freeze(cell.Value.Ref);
                        }
                    }
                    if (fn.ModuleGlobals is { } mg)
                    {
                        frozenArrays ??= [with(ReferenceEqualityComparer.Instance)];
                        if (frozenArrays.Add(mg))
                        {
                            for (int i = 0; i < mg.Length; i++)
                            {
                                if (!mg[i].IsUnassigned) Freezer.Freeze(mg[i].ToObject());
                            }
                        }
                    }
                }
                else
                {
                    for (var f = fn.Closure; f is not null; f = f.Parent)
                    {
                        foreach (var v in f.Vars.Values) Freezer.Freeze(v);
                    }
                }
            }
        }
        finally
        {
            _freezeQueue = null;
        }
    }
}

/// <summary>
/// A tree-walking Starlark interpreter. Each <see cref="Interpreter"/> holds the universe of predeclared
/// names (builtins and host-defined values) and the module loader for <c>load()</c>.
/// </summary>
/// <remarks>
/// <para>
/// An instance is not thread-safe: use one per thread, or serialize calls. <see cref="Execute(AstModule)"/> runs
/// synchronously on the calling thread and records <see cref="StringElements"/> in a thread-static for the duration
/// of the call, so a host function must not hand control to another thread that evaluates Starlark values.
/// Frozen values are immutable and may be shared between interpreters.
/// </para>
/// <para>
/// For untrusted scripts set <see cref="MaxSteps"/>, <see cref="Timeout"/> and/or <see cref="Cancellation"/>.
/// Call depth is already bounded.
/// </para>
/// </remarks>
public sealed class Interpreter
{
    private enum Flow { Normal, Break, Continue, Return }

    /// <summary>
    /// Feature switch allowing Native AOT / Blazor WASM trimmers to strip out the reference <see cref="Engine.TreeWalker"/>
    /// engine when <c>Starlark.Eval.EnableTreeWalker</c> is set to <c>false</c>.
    /// </summary>
    [FeatureSwitchDefinition("Starlark.Eval.EnableTreeWalker")]
    internal static bool IsTreeWalkerSupported =>
        !AppContext.TryGetSwitch("Starlark.Eval.EnableTreeWalker", out bool enabled) || enabled;

    private static Engine DefaultEngine()
    {
        if (!IsTreeWalkerSupported) return Engine.Bytecode;
        var env = Environment.GetEnvironmentVariable("STARLARK_ENGINE");
        if (string.Equals(env, "tree", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(env, "treewalker", StringComparison.OrdinalIgnoreCase))
        {
            return Engine.TreeWalker;
        }
        return Engine.Bytecode;
    }

    /// <summary>
    /// Which execution engine runs scripts (<see cref="Engine.Bytecode"/> or <see cref="Engine.TreeWalker"/>).
    /// Defaults to <see cref="Engine.Bytecode"/> unless overridden by <c>STARLARK_ENGINE=tree</c>.
    /// </summary>
    public Engine Engine { get; set; } = DefaultEngine();

    private const int DefaultCallDepth = 150;
    private const int DefaultRecursionDepth = 1000;

    private int? _maxCallDepth;

    /// <summary>
    /// The deepest chain of script calls. The default is 150 without recursion and 1000 with <see cref="Dialect.EnableRecursion"/>;
    /// the thread's remaining stack is checked as well, so a larger value cannot crash the process, only end the run with an error sooner.
    /// </summary>
    public int MaxCallDepth
    {
        get => _maxCallDepth ?? (Dialect.EnableRecursion ? DefaultRecursionDepth : DefaultCallDepth);
        set => _maxCallDepth = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    private long _scriptStackSize;

    /// <summary>
    /// The stack size, in bytes, of a dedicated thread to run each script on, or 0 (the default) to run on the calling thread.
    /// </summary>
    /// <remarks>
    /// <para>
    /// How deep a script can recurse (with <see cref="Dialect.EnableRecursion"/>) or nest is bounded by <see cref="MaxCallDepth"/>
    /// and by the stack of the thread it runs on: the remaining stack is checked on every call, so running short ends the run
    /// with an ordinary error ("Starlark stack overflow", "nested too deeply"), never a crash. An ordinary thread has 1 MB,
    /// enough for about 1,000 nested calls of a simple function. To go further, as Starlark-Go does (100,000 calls), raise
    /// <see cref="MaxCallDepth"/> and set this to a larger stack, for example 256 MB.
    /// </para>
    /// <para>
    /// When set, every outermost run (<see cref="Execute(AstModule)"/>, <see cref="Execute(string, string)"/>, <see cref="Eval"/>,
    /// <see cref="CallValue"/>, <see cref="Call{T}"/>, a script function called from the host) starts a new thread with this
    /// stack, runs the script there and waits for it. The result, or the exception with its original stack trace, comes back
    /// to the caller unchanged; <see cref="Cancellation"/> and <see cref="Timeout"/> work as before. A call made while a script
    /// is already running on the calling thread (a host function calling back into the script) stays on that thread.
    /// </para>
    /// <para>
    /// The trade-off: each run pays for starting a thread (tens of microseconds), the stack is reserved address space
    /// (committed only as it is used, but a 256 MB reservation per concurrent run adds up on 32-bit hosts), and host
    /// functions run on the script's thread rather than the caller's, so they must not rely on thread affinity (a UI thread,
    /// a thread-static set by the caller). Leave it at 0 unless scripts need deep recursion.
    /// </para>
    /// <para>
    /// Browser WebAssembly and WASI cannot start threads (<see cref="Futures.FutureLimits.ThreadsUnavailable"/>); there the
    /// setting is ignored and scripts run on the calling thread, whose stack bounds them as usual.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative, or positive but below 256 KB.</exception>
    public long ScriptStackSize
    {
        get => _scriptStackSize;
        set => _scriptStackSize = value == 0 || (value >= MinScriptStackSize && value <= int.MaxValue)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, $"ScriptStackSize must be 0 or between {MinScriptStackSize} and {int.MaxValue} bytes");
    }

    /// <summary>The smallest <see cref="ScriptStackSize"/> accepted (256 KB): less would make ordinary scripts fail.</summary>
    public const long MinScriptStackSize = 256 * 1024;

    /// <summary>
    /// Runs <paramref name="run"/> on a new thread of <see cref="ScriptStackSize"/> bytes of stack when that is set, the
    /// platform can start threads and no script is already running on this thread; otherwise runs it here. Waits for it, and
    /// returns its result or rethrows its exception with the original stack trace.
    /// </summary>
    private T OnScriptStack<T>(Func<T> run)
    {
        if (_scriptStackSize == 0 || ExecutionContext.Current is not null || Futures.FutureLimits.ThreadsUnavailable) return run();
        T result = default!;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            // Nothing may escape a thread's delegate: an unhandled exception there ends the process.
            try { result = run(); }
            catch (Exception e) { failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e); }
        }, (int)_scriptStackSize)
        {
            IsBackground = true,
            Name = ThreadName.Length > 0 ? ThreadName : "starlark-script",
        };
        thread.Start();
        // The script thread polls Cancellation and Timeout itself (they are read from this interpreter when its run starts), so
        // it ends promptly when either fires; joining it is enough, and it means the run never outlives the call.
        thread.Join();
        failure?.Throw();
        return result;
    }

    /// <summary>The name given to each run's thread, for debugging; scripts and host functions can read it with <see cref="ScriptThread.Name"/>.</summary>
    public string ThreadName { get; set; } = "";

    /// <summary>Host data copied into the thread-locals of every run that starts, before the script executes. Scripts cannot see it.</summary>
    public Dictionary<string, object?>? ThreadLocals { get; set; }

    /// <summary>
    /// The thread that is running script code on the calling thread, or null if none is. This is the way to reach the thread from
    /// a function registered with <c>Define</c>; a function registered with <c>Register</c> can instead declare a <see cref="ScriptThread"/> parameter.
    /// </summary>
    public ScriptThread? CurrentThread => ExecutionContext.Current is { } ctx && ReferenceEquals(ctx.Interpreter, this) ? new ScriptThread(ctx, null) : null;

    private readonly Dictionary<string, object?> _universe = [];
    private readonly Dictionary<string, Module?> _moduleCache = [];

    /// <summary>Loads a module by the identifier given to <c>load()</c>: returns its source, or null if unknown.</summary>
    public Func<string, string?>? SourceLoader { get; set; }

    /// <summary>
    /// Asynchronous counterpart of <see cref="SourceLoader"/> used during <see cref="ExecuteAsync(string, string)"/> and
    /// <see cref="CallValueAsync"/> so <c>load()</c> can fetch remote or async modules without blocking the calling thread.
    /// </summary>
    public Func<string, CancellationToken, ValueTask<string?>>? AsyncSourceLoader { get; set; }

    /// <summary>
    /// Optional fast loader returning a precompiled <see cref="CompiledProgram"/> for <c>load()</c>, skipping
    /// parsing and bytecode compilation when available.
    /// </summary>
    public Func<string, CompiledProgram?>? CompiledModuleLoader { get; set; }

    /// <summary>Optional Tier-2 CIL JIT compiler (implemented by <c>Starlark.Jit</c>) for hot leaf functions.</summary>
    public Vm.IVmJitCompiler? JitCompiler { get; set; }

    /// <summary>Optional bytecode VM debugger hook for breakpoints, single-stepping, and live frame inspection.</summary>
    public Vm.IVmDebugger? Debugger { get; set; }

    /// <summary>Optional bytecode VM profiler collecting per-function step counts and folded flamegraph stacks.</summary>
    public Vm.VmProfiler? Profiler { get; set; }

    /// <summary>Text written by <c>print()</c>.</summary>
    public Action<string> Print { get; set; } = Console.WriteLine;

    private Dialect _dialect = Dialect.Standard;
    private readonly Dictionary<string, object?> _futureNames = [];

    /// <summary>
    /// The language features to accept. Setting a dialect that enables futures also defines <c>parallel_map</c>,
    /// <c>spawn</c> and <c>all_of</c> (and <c>first_of</c> under the nondeterministic flag).
    /// </summary>
    public Dialect Dialect
    {
        get => _dialect;
        set
        {
            _dialect = value;
            Futures.FutureBuiltins.Sync(_universe, this, _futureNames);
        }
    }

    /// <summary>Limits on the tasks a run may start. Only used when <see cref="Dialect.EnableFutures"/> is set.</summary>
    public Futures.FutureLimits FutureLimits { get; set; } = new();

    /// <summary>
    /// Statistics of the most recent top-level run that started tasks (spawns, peak live futures, peak concurrency,
    /// leaked tasks), or null if it started none.
    /// </summary>
    /// <remarks>Use <see cref="LastRunSteps"/> for the step count of every run, whether or not it started tasks.</remarks>
    public Futures.RunStats? LastRunStats { get; private set; }

    /// <summary>
    /// The steps the most recent outermost run took (an <see cref="Execute(AstModule)"/>, <see cref="Eval"/>,
    /// <see cref="CallValue"/> or function call made from the host), including the steps of tasks it collected. Set when the
    /// run ends, whether it succeeded or failed; 0 before the first run. Steps are counted whether or not a limit is set.
    /// </summary>
    public long LastRunSteps { get; private set; }

    internal void RecordRun(Futures.RunStats stats) => LastRunStats = stats;

    internal void RecordSteps(long steps) => LastRunSteps = steps;

    /// <summary>
    /// The unit of string length, indexing and slicing. <see cref="StringElements.Utf8"/> (default) matches the Go and Rust
    /// implementations, so offsets agree with them; <see cref="StringElements.Utf16"/> matches Java and .NET strings.
    /// </summary>
    public StringElements StringElements { get; set; } = StringElements.Utf8;

    /// <summary>
    /// The spec makes rebinding a global a static error. Set this to allow it, as some implementations
    /// (and tests that reuse names) do.
    /// </summary>
    public bool AllowGlobalReassign { get; set; }

    /// <summary>
    /// The most statements and expressions one <see cref="Execute(AstModule)"/> call may evaluate, or 0 for no limit.
    /// Exceeding it throws <see cref="ExecutionLimitException"/>. This bounds runaway loops in untrusted scripts.
    /// </summary>
    public long MaxSteps { get; set; }

    /// <summary>The longest one <see cref="Execute(AstModule)"/> call may run, or null for no limit.</summary>
    public TimeSpan? Timeout { get; set; }

    /// <summary>Cancels a running script cooperatively; checked on the same schedule as <see cref="MaxSteps"/>.</summary>
    public CancellationToken Cancellation { get; set; }

    /// <summary>
    /// The largest single object (string, list, tuple, bytes) one operation may build, in bytes, or 0 for no limit.
    /// It is checked before repetition, concatenation and <c>join</c> allocate, so <c>'x' * 10**9</c> fails at once.
    /// Exceeding it throws <see cref="ExecutionLimitException"/> with <see cref="ExecutionLimitException.Limit"/> "memory".
    /// It bounds each allocation, not the sum of all of them: combine it with <see cref="MaxSteps"/> and <see cref="Timeout"/>.
    /// </summary>
    public long MaxAllocatedBytes { get; set; }

    /// <summary>
    /// Whether script code is running on the calling thread. False between calls: no run state is left behind on a
    /// thread after <see cref="Execute(AstModule)"/>, <see cref="CallValue"/> or a function call returns.
    /// </summary>
    public static bool IsRunningScript => ExecutionContext.Current is not null;

    /// <summary>The context of the run on the calling thread. Every evaluation path installs one before it runs script code.</summary>
    private static ExecutionContext Ctx => ExecutionContext.Current
        ?? throw new InvalidOperationException("No execution context is installed on this thread");

    /// <summary>Counts one unit of work and, every 1024 units, checks the time and cancellation budgets.</summary>
    private static void Step() => Ctx.Step();

    /// <summary>
    /// Waits for a task returned by an asynchronous host function. The script stays synchronous: its thread blocks here
    /// until the task completes (so the thread-bound <see cref="StringElements"/> mode stays valid), but the wait ends
    /// early with <see cref="OperationCanceledException"/> when <see cref="Cancellation"/> is cancelled, or with
    /// <see cref="ExecutionLimitException"/> when <see cref="Timeout"/> runs out.
    /// </summary>
    /// <remarks>
    /// Do not run scripts that call asynchronous host functions on a thread with a single-threaded
    /// <see cref="SynchronizationContext"/> (a UI thread): a task that needs that thread to finish would deadlock.
    /// Run the script on a thread-pool thread instead, for example with <c>Task.Run</c>.
    /// </remarks>
    internal void AwaitHostTask(Task task, string? function = null)
    {
        var ctx = Ctx;
        try
        {
            if (!ExecutionContext.WaitUntilDeadline(task, ctx.DeadlineTicks, ctx.Token))
            {
                throw new ExecutionLimitException("time", $"Script exceeded the time limit of {Timeout}");
            }
        }
        catch (AggregateException e)
        {
            // A task can fault with several exceptions (Task.WhenAll); report the first.
            var inner = e.Flatten().InnerExceptions.FirstOrDefault() ?? e;
            string shown = function is null ? "Host function" : $"Host function `{function}`";
            // A task cancelled on its own is the host function's failure, not the run's cancellation.
            if (inner is OperationCanceledException && !ctx.Token.IsCancellationRequested)
            {
                throw new StarlarkException($"{shown} was cancelled");
            }
            if (inner is StarlarkException or ExecutionLimitException or OperationCanceledException)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inner).Throw();
            }
            throw new StarlarkException($"{shown} failed: {inner.Message}");
        }
    }

    private readonly object? _defaultRange;

    internal bool HasDefaultRange => _universe.TryGetValue("range", out var r) && ReferenceEquals(r, _defaultRange);

    public Interpreter()
    {
        Builtins.Install(_universe);
        _universe.TryGetValue("range", out _defaultRange);
    }

    /// <summary>
    /// Predeclare a typed .NET function. Arguments are converted from Starlark values by parameter type (positional,
    /// by name in snake_case or as declared, with C# defaults honoured) and the result is converted back, so
    /// <c>it.Register("add", (int a, int b) =&gt; a + b)</c> needs no argument handling.
    /// </summary>
    /// <param name="name">The name scripts call.</param>
    /// <param name="function">The function.</param>
    /// <param name="threadSafe">True if the function may be called from several tasks at once; otherwise calls from tasks take turns.</param>
    /// <param name="asFuture">
    /// With futures enabled, a function that returns a task starts it and returns a future the script collects later with
    /// <c>get()</c> or <c>all_of()</c>, so several host operations can overlap. The number in flight is capped by
    /// <see cref="Futures.FutureLimits.MaxHostOperations"/>. Called from inside a task, it simply waits for its result.
    /// Without this option a task-returning function always waits.
    /// </param>
    public void Register(string name, Delegate function, bool threadSafe = false, bool asFuture = false)
    {
        _universe[name] = Interop.Wrap(name, function, threadSafe, asFuture);
        _hostNames.Add(name);
        var signature = HostTypes.SignatureOf(name, function.Method);
        // With futures enabled, a task-returning function registered asFuture hands the script a future, not the value.
        bool returnsTask = function.Method.ReturnType == typeof(Task) || function.Method.ReturnType == typeof(ValueTask)
            || (function.Method.ReturnType.IsGenericType &&
                (function.Method.ReturnType.GetGenericTypeDefinition() == typeof(Task<>) || function.Method.ReturnType.GetGenericTypeDefinition() == typeof(ValueTask<>)));
        if (asFuture && returnsTask && Dialect.EnableFutures) signature = signature with { Result = new Ty.Name("future") };
        _hostFunctions[name] = signature;
        _hostTypes.Remove(name);
    }

    /// <summary>Predeclare a host object as a struct: properties become fields and public methods become calls.</summary>
    public void Expose(string name, object target)
    {
        _universe[name] = Interop.Expose(target);
        _hostNames.Add(name);
        _universeFrozen = false;
        _hostFunctions.Remove(name);
        _hostTypes[name] = HostTypes.ForExposed(target);
    }

    /// <summary>Predeclare any .NET value, converted with <see cref="Interop.ToStar(object?, bool)"/>.</summary>
    public void DefineValue(string name, object? value)
    {
        _universe[name] = Interop.ToStar(value);
        _hostNames.Add(name);
        _universeFrozen = false;
        _hostFunctions.Remove(name);
        if (value is not null && value is not IHostValue) _hostTypes[name] = HostTypes.ForResult(value.GetType(), 0);
        else _hostTypes.Remove(name);
    }

    private bool _universeFrozen;
    private readonly Lock _universeGate = new();

    /// <summary>Taken around host calls made from tasks, unless the function was registered as thread-safe.</summary>
    internal readonly Lock HostCallLock = new();

    /// <summary>
    /// Freezes everything host code has defined, so tasks only ever read immutable data. Host values must be marked
    /// <see cref="IThreadSafeHostValue"/>. Called when the first task of a run starts.
    /// </summary>
    internal void FreezeUniverse()
    {
        lock (_universeGate)
        {
            if (_universeFrozen) return;
            foreach (var (name, value) in _universe)
            {
                if (value is IHostValue h and not IThreadSafeHostValue)
                {
                    throw new StarlarkException($"Host value `{name}` is not thread-safe, so it cannot be used while tasks run: implement IThreadSafeHostValue");
                }
                Freezer.Freeze(value);
            }
            _universeFrozen = true;
        }
    }

    private readonly Dictionary<string, TypeCheck.Signature> _hostFunctions = [];
    private readonly Dictionary<string, Ty> _hostTypes = [];
    private readonly HashSet<string> _hostNames = [];

    /// <summary>
    /// Optional per-run host state (the analogue of Starlark-Rust's <c>Evaluator.extra</c>) visible to registered host
    /// functions via <see cref="HostContext{T}"/> or <see cref="ScriptThread.GetHostContext{T}"/>, never to scripts
    /// (<c>HOST-RUN-004</c>). Can also be passed per call to <see cref="Execute(string, string, object?)"/>.
    /// </summary>
    public object? HostContext { get; set; }

    /// <summary>
    /// Sorted list of every global name currently visible to scripts in this interpreter's universe
    /// (built-ins, enabled dialect extensions, and host registrations) (<c>HOST-SAFE-005</c>).
    /// </summary>
    public IReadOnlyList<string> VisibleNames => _universe.Keys.Order(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Returns a read-only audit snapshot of every universe name, host registration, dialect setting, and loader
    /// exposed to scripts before execution (<c>HOST-SAFE-005</c>).
    /// </summary>
    public InterpreterCapabilities GetCapabilities() => new(
        VisibleNames,
        _hostNames.Order(StringComparer.Ordinal).ToArray(),
        Dialect,
        SourceLoader is not null,
        AsyncSourceLoader is not null,
        CompiledModuleLoader is not null);

    /// <summary>
    /// Call a global function defined by a script (for example <c>def decide(order)</c>) from the host, converting
    /// arguments with <see cref="Interop.ToStar(object?, bool)"/> and the result to <typeparamref name="T"/>.
    /// </summary>
    public T Call<T>(Module module, string function, params object?[] args)
    {
        if (!module.TryGet(function, out var f)) throw new StarlarkException($"Module has no global named `{function}`");
        return (T)Interop.FromStar(CallValue(f, args.Select(a => Interop.ToStar(a)).ToArray()), typeof(T))!;
    }

    /// <summary>
    /// Predeclare a global visible in every module. It replaces any earlier definition of the name, including the C# signature
    /// or type that <see cref="Register"/>, <see cref="Expose"/> or <see cref="DefineValue"/> recorded for the type checker.
    /// </summary>
    public void Define(string name, object? value)
    {
        _universe[name] = value;
        _hostNames.Add(name);
        _universeFrozen = false;
        _hostFunctions.Remove(name);
        _hostTypes.Remove(name);
    }

    /// <summary>
    /// Predeclare a function that receives the raw Starlark arguments: the interpreter, the positional arguments and the
    /// keyword arguments, and returns a Starlark value. The type checker treats it as accepting anything. It replaces any
    /// earlier definition of the name.
    /// </summary>
    public void Define(string name, Func<Interpreter, IReadOnlyList<object?>, IReadOnlyList<KeyValuePair<string, object?>>, object?> fn)
    {
        _universe[name] = new Builtin(name, fn);
        _hostNames.Add(name);
        _universeFrozen = false;
        _hostFunctions.Remove(name);
        _hostTypes.Remove(name);
    }

    // ------------------------------------------------------------------ entry points

    /// <summary>Parse, resolve and run a module, then freeze its globals.</summary>
    public Module Execute(string filename, string source)
    {
        var ast = AstModule.Parse(filename, source, Dialect);
        return Execute(ast);
    }

    /// <summary>
    /// Parse, resolve and run a module with a per-run <paramref name="hostContext"/> visible to host functions via
    /// <see cref="HostContext{T}"/> or <see cref="ScriptThread.GetHostContext{T}"/>, restoring the previous context on exit.
    /// </summary>
    public Module Execute(string filename, string source, object? hostContext)
    {
        var previous = HostContext;
        HostContext = hostContext;
        try { return Execute(filename, source); }
        finally { HostContext = previous; }
    }

    /// <summary>
    /// Statically check a module's types without running it. Reports calls with wrong argument types, operators on
    /// types that do not support them, mismatched returns, and so on. Never throws for a type error.
    /// </summary>
    public TypeCheck.TypeCheckResult Typecheck(string filename, string source)
    {
        var ast = AstModule.Parse(filename, source, Dialect);
        return Typecheck(ast);
    }

    /// <summary>
    /// Type checks a parsed module and every module it loads through <see cref="SourceLoader"/> (each once). Errors
    /// from loaded modules carry their own <see cref="TypeCheck.TypeDiagnostic.CodeMap"/>, so snippets name the right
    /// file. Names imported with <c>load()</c> are typed <c>typing.Any</c>. A module the loader cannot supply is left
    /// for <see cref="Execute(AstModule)"/> to report.
    /// </summary>
    /// <remarks>
    /// The check obeys <see cref="Timeout"/> and <see cref="Cancellation"/> as a run does, with the same exceptions; when it
    /// is part of <see cref="Execute(AstModule)"/> (<see cref="TypecheckBeforeExecute"/>), the check and the run each get the
    /// full timeout.
    /// </remarks>
    public TypeCheck.TypeCheckResult Typecheck(AstModule ast) => TypecheckWithLoads(ast, [], TypeCheck.CheckBudget.For(this));

    private TypeCheck.TypeCheckResult TypecheckWithLoads(AstModule ast, HashSet<string> seen, TypeCheck.CheckBudget budget)
    {
        var result = TypeCheck.TypeChecker.Check(ast, _universe.ContainsKey, _hostTypes, _hostFunctions, budget);
        var errors = result.Errors.ToList();
        var approximations = result.Approximations.ToList();
        var loads = new List<string>();
        void Collect(Stmt s)
        {
            StackGuard.CheckSyntax();
            if (s is LoadStmt l) loads.Add(l.Module.Value);
            s.VisitStmt(Collect);
        }
        Collect(ast.Statement);
        foreach (var id in loads)
        {
            if (!seen.Add(id) || (SourceLoader?.Invoke(id) ?? StandardLibrary.Read(id)) is not { } source) continue;
            var loaded = TypecheckWithLoads(AstModule.Parse(id, source, Dialect), seen, budget);
            errors.AddRange(loaded.Errors);
            approximations.AddRange(loaded.Approximations);
        }
        return new TypeCheck.TypeCheckResult { Errors = errors, Approximations = approximations, Types = result.Types };
    }

    /// <summary>
    /// When true, <see cref="Execute(AstModule)"/> type checks the module first and refuses to run it if the checker
    /// reports errors. Off by default, as in the Rust crate (checking is opt-in).
    /// </summary>
    public bool TypecheckBeforeExecute { get; set; }

    /// <summary>Resolve and run a parsed module, then freeze its globals (on a thread of <see cref="ScriptStackSize"/> if set).</summary>
    public Module Execute(AstModule ast) => OnScriptStack(() => ExecuteHere(ast));

    /// <summary>Parse and compile a module once into an immutable, reusable <see cref="CompiledProgram"/>.</summary>
    public CompiledProgram Compile(string filename, string source) => Compile(AstModule.Parse(filename, source, Dialect));

    /// <summary>Compile a parsed module once into an immutable, reusable <see cref="CompiledProgram"/>.</summary>
    public CompiledProgram Compile(AstModule ast)
    {
        var code = Vm.BytecodeCompiler.CompileModule(ast, _universe.ContainsKey, AllowGlobalReassign);
        return new CompiledProgram(code, Dialect, AllowGlobalReassign);
    }

    /// <summary>Execute a previously compiled <see cref="CompiledProgram"/> without re-parsing or re-compiling.</summary>
    public Module Execute(CompiledProgram program) => OnScriptStack(() =>
    {
        if (ExecutionContext.Current is { IsTask: true }) throw new StarlarkException("`Execute` cannot run inside a task");
        using var vmScope = ExecutionContext.EnterRun(this);
        return Vm.Vm.ExecuteModule(this, Ctx, program.Code, checkCollected: vmScope.IsOutermost);
    });

    /// <summary>Execute a previously compiled <see cref="CompiledProgram"/> with a per-run <paramref name="hostContext"/>.</summary>
    public Module Execute(CompiledProgram program, object? hostContext)
    {
        var previous = HostContext;
        HostContext = hostContext;
        try { return Execute(program); }
        finally { HostContext = previous; }
    }

    /// <summary>
    /// Parse, compile, and run a module asynchronously on the bytecode VM, cooperatively suspending on futures
    /// (<c>get()</c>, <c>all_of()</c>, <c>first_of()</c>, <c>parallel_map()</c>), async <c>load()</c>, and async host operations.
    /// </summary>
    public Task<Module> ExecuteAsync(string filename, string source) => ExecuteAsync(AstModule.Parse(filename, source, Dialect));

    /// <summary>Parse, compile, and run a module asynchronously with a per-run <paramref name="hostContext"/>.</summary>
    public async Task<Module> ExecuteAsync(string filename, string source, object? hostContext)
    {
        var previous = HostContext;
        HostContext = hostContext;
        try { return await ExecuteAsync(filename, source).ConfigureAwait(false); }
        finally { HostContext = previous; }
    }

    /// <summary>
    /// Compile and run a parsed module asynchronously on the bytecode VM, cooperatively suspending on futures,
    /// async <c>load()</c>, and async host operations without blocking the calling thread.
    /// </summary>
    public Task<Module> ExecuteAsync(AstModule ast)
    {
        if (TypecheckBeforeExecute)
        {
            var result = Typecheck(ast);
            if (result.Errors.Count > 0)
            {
                var first = result.Errors[0];
                var e = new StarlarkException(first.Message);
                e.AttachLocation(first.Span, first.CodeMap);
                throw e;
            }
        }
        return ExecuteAsync(Compile(ast));
    }

    /// <summary>Execute a precompiled <see cref="CompiledProgram"/> asynchronously on the bytecode VM.</summary>
    public async Task<Module> ExecuteAsync(CompiledProgram program)
    {
        if (ExecutionContext.Current is { IsTask: true }) throw new StarlarkException("`Execute` cannot run inside a task");
        var ctx = new ExecutionContext(this);
        try
        {
            return await Vm.Vm.ExecuteModuleAsync(this, ctx, program.Code, checkCollected: true).ConfigureAwait(false);
        }
        finally
        {
            foreach (var f in ctx.Spawned.ToList()) f.Abandon(ctx);
            if (ctx.Run is { } run && ctx.OwnsRun)
            {
                run.Dispose();
                RecordRun(run.Stats with { Steps = ctx.Steps });
                ctx.Run = null;
                ctx.OwnsRun = false;
            }
            RecordSteps(ctx.Steps);
        }
    }

    /// <summary>Execute a precompiled <see cref="CompiledProgram"/> asynchronously with a per-run <paramref name="hostContext"/>.</summary>
    public async Task<Module> ExecuteAsync(CompiledProgram program, object? hostContext)
    {
        var previous = HostContext;
        HostContext = hostContext;
        try { return await ExecuteAsync(program).ConfigureAwait(false); }
        finally { HostContext = previous; }
    }

    /// <summary>Calls a VM-compiled Starlark function asynchronously, cooperatively suspending on futures and async host calls.</summary>
    public async Task<object?> CallValueAsync(object? callee, IReadOnlyList<object?> args,
        IReadOnlyList<KeyValuePair<string, object?>>? kwargs = null)
    {
        if (callee is not StarFunction { Code: not null } sf)
        {
            return CallValue(callee, args, kwargs);
        }
        var ctx = new ExecutionContext(this);
        try
        {
            var result = await Vm.Vm.CallFunctionAsync(this, ctx, sf, args, kwargs ?? NoKwargs).ConfigureAwait(false);
            Futures.FutureBuiltins.CheckAllCollected(ctx);
            return result;
        }
        finally
        {
            foreach (var f in ctx.Spawned.ToList()) f.Abandon(ctx);
            if (ctx.Run is { } run && ctx.OwnsRun)
            {
                run.Dispose();
                RecordRun(run.Stats with { Steps = ctx.Steps });
                ctx.Run = null;
                ctx.OwnsRun = false;
            }
            RecordSteps(ctx.Steps);
        }
    }

    private Module ExecuteHere(AstModule ast)
    {
        if (TypecheckBeforeExecute)
        {
            var result = Typecheck(ast);
            if (result.Errors.Count > 0)
            {
                var first = result.Errors[0];
                var e = new StarlarkException(first.Message);
                e.AttachLocation(first.Span, first.CodeMap);
                throw e;
            }
        }
        if (ExecutionContext.Current is { IsTask: true }) throw new StarlarkException("`Execute` cannot run inside a task");
        if (Engine == Engine.Bytecode || !IsTreeWalkerSupported)
        {
            var code = Vm.BytecodeCompiler.CompileModule(ast, _universe.ContainsKey, AllowGlobalReassign);
            using var vmScope = ExecutionContext.EnterRun(this);
            return Vm.Vm.ExecuteModule(this, Ctx, code, checkCollected: vmScope.IsOutermost);
        }
        var names = Resolver.Resolve(ast, _universe.ContainsKey, AllowGlobalReassign);
        var frame = new Frame(null, names, isModule: true);
        // Budgets cover the outermost call, including every module it loads: a nested Execute reuses the context.
        using var scope = ExecutionContext.EnterRun(this);
        Ctx.PushFrame("<module>", ast.CodeMap);
        try
        {
            ExecStmt(ast.Statement, frame, ast.CodeMap);
        }
        finally
        {
            Ctx.PopFrame();
        }
        if (scope.IsOutermost) Futures.FutureBuiltins.CheckAllCollected(Ctx);
        foreach (var v in frame.Vars.Values) Freezer.Freeze(v);
        frame.Sealed = true;
        return new Module(frame.Vars);
    }

    /// <summary>Evaluate a single expression, e.g. <c>Eval("1 + 2")</c>.</summary>
    /// <exception cref="StarlarkSyntaxException">The text does not parse, or is not a single expression.</exception>
    public object? Eval(string expression) => OnScriptStack(() => EvalHere(expression));

    // An empty tuple that parsed from the text is the text's own when the text has a '(' before any comment; otherwise it is
    // the wrapper's, and there was no expression. (A '(' inside a string literal cannot leave the value an empty tuple.)
    private static bool HasOwnTuple(string expression)
    {
        int hash = expression.IndexOf('#');
        int paren = expression.IndexOf('(');
        return paren >= 0 && (hash < 0 || paren < hash);
    }

    private object? EvalHere(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        var ast = AstModule.Parse("<eval>", "_ = (" + expression + "\n)", Dialect);
        // Text that closes the wrapper's parenthesis can smuggle in statements; only one plain expression is accepted.
        // Text with no expression at all ("", blanks, a comment) would parse as the wrapper's own empty tuple.
        if (ast.Statement is not AssignStmt { Target: IdentTarget { Ident.Name: "_" }, Type: null } assign ||
            (assign.Value is TupleExpr { Items.Count: 0 } && !HasOwnTuple(expression)))
        {
            throw new StarlarkSyntaxException("Eval expects a single expression", ast.Statement.Span, ast.CodeMap);
        }
        if (Engine == Engine.Bytecode || !IsTreeWalkerSupported)
        {
            var code = Vm.BytecodeCompiler.CompileEval(ast, assign.Value, _universe.ContainsKey);
            using var vmScope = ExecutionContext.EnterRun(this);
            var vmValue = Vm.Vm.EvalExpression(this, Ctx, code);
            if (vmScope.IsOutermost) Futures.FutureBuiltins.CheckAllCollected(Ctx);
            return vmValue;
        }
        var names = Resolver.Resolve(ast, _universe.ContainsKey, allowGlobalReassign: true);
        var frame = new Frame(null, names, isModule: true);
        using var scope = ExecutionContext.EnterRun(this);
        var value = EvalExpr(assign.Value, frame, ast.CodeMap);
        if (scope.IsOutermost) Futures.FutureBuiltins.CheckAllCollected(Ctx);
        return value;
    }

    internal object? LookupUniversal(string name) =>
        _universe.TryGetValue(name, out var u) ? u : throw new StarlarkException($"Variable `{name}` not found");

    internal bool TryGetCachedModule(string id, out Module? module) => _moduleCache.TryGetValue(id, out module);

    internal Vm.CodeObject BeginVmLoad(string id, ExecutionContext ctx, out int savedDepth, out object[] savedActive)
    {
        if (_loadDepth >= MaxLoadDepth)
        {
            throw new StarlarkException($"load() nesting exceeds {MaxLoadDepth} modules or the thread's stack (module `{id}`)");
        }
        if (CompiledModuleLoader?.Invoke(id) is { } precompiled)
        {
            return EnterVmLoadCode(id, precompiled.Code, ctx, out savedDepth, out savedActive);
        }
        string src = SourceLoader?.Invoke(id) ?? StandardLibrary.Read(id) ?? throw new StarlarkException($"Cannot load module `{id}`");
        return BeginVmLoadFromSource(id, src, ctx, out savedDepth, out savedActive);
    }

    internal Vm.CodeObject BeginVmLoadFromSource(string id, string src, ExecutionContext ctx, out int savedDepth, out object[] savedActive)
    {
        if (_loadDepth >= MaxLoadDepth)
        {
            throw new StarlarkException($"load() nesting exceeds {MaxLoadDepth} modules or the thread's stack (module `{id}`)");
        }
        var ast = AstModule.Parse(id, src, Dialect);
        if (TypecheckBeforeExecute)
        {
            var result = Typecheck(ast);
            if (result.Errors.Count > 0)
            {
                var first = result.Errors[0];
                var e = new StarlarkException(first.Message);
                e.AttachLocation(first.Span, first.CodeMap);
                throw e;
            }
        }
        var code = Vm.BytecodeCompiler.CompileModule(ast, _universe.ContainsKey, AllowGlobalReassign);
        return EnterVmLoadCode(id, code, ctx, out savedDepth, out savedActive);
    }

    internal Vm.CodeObject EnterVmLoadCode(string id, Vm.CodeObject code, ExecutionContext ctx, out int savedDepth, out object[] savedActive)
    {
        _moduleCache[id] = null;
        savedDepth = ctx.Depth;
        savedActive = ctx.Active.ToArray();
        ctx.Depth = 0;
        ctx.Active.Clear();
        _loadDepth++;
        return code;
    }

    internal void FinishVmLoad(string id, Module module, ExecutionContext ctx, int savedDepth, object[] savedActive)
    {
        _moduleCache[id] = module;
        _loadDepth--;
        ctx.Depth = savedDepth;
        ctx.Active.Clear();
        foreach (var x in savedActive) ctx.Active.Add(x);
    }

    internal void AbortVmLoad(string id, ExecutionContext ctx, int savedDepth, object[] savedActive)
    {
        _moduleCache.Remove(id);
        _loadDepth--;
        ctx.Depth = savedDepth;
        ctx.Active.Clear();
        foreach (var x in savedActive) ctx.Active.Add(x);
    }

    // ------------------------------------------------------------------ statements

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // see EvalExpr
    private Flow ExecStmt(Stmt stmt, Frame f, CodeMap cm)
    {
        Step();
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack()) throw OutOfStack();
        try
        {
            return ExecStmtInner(stmt, f, cm);
        }
        catch (StarlarkException e) when (e.AttachLocation(stmt.Span, cm))
        {
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Flow ExecStmtInner(Stmt stmt, Frame f, CodeMap cm)
    {
        switch (stmt)
        {
            case StatementsStmt s:
                foreach (var x in s.Statements)
                {
                    var flow = ExecStmt(x, f, cm);
                    if (flow != Flow.Normal) return flow;
                }
                return Flow.Normal;

            case ExpressionStmt e:
                EvalExpr(e.Expr, f, cm);
                return Flow.Normal;

            case AssignStmt a:
                ExecAssign(a, f, cm);
                return Flow.Normal;

            case AssignModifyStmt m:
                AssignModify(m, f, cm);
                return Flow.Normal;

            case IfStmt i:
                if (Types.Truthy(EvalExpr(i.Condition, f, cm)))
                {
                    return ExecStmt(i.Then, f, cm);
                }
                return i.Else is null ? Flow.Normal : ExecStmt(i.Else, f, cm);

            case ForStmt fo:
                return ExecFor(fo, f, cm);

            case DefStmt d:
                f.Vars[d.Name.Name] = MakeFunction(d.Name.Name, d, d.Parameters, d.Body, null, f, cm);
                return Flow.Normal;

            case ReturnStmt r:
                f.ReturnValue = r.Value is null ? null : EvalExpr(r.Value, f, cm);
                return Flow.Return;

            case BreakStmt:
                return Flow.Break;
            case ContinueStmt:
                return Flow.Continue;
            case PassStmt:
                return Flow.Normal;

            case LoadStmt l:
                ExecLoad(l, f);
                return Flow.Normal;
        }
        throw new InvalidOperationException(stmt.GetType().Name);
    }

    // Its own method, so ExecStmtInner's frame (on the stack once per nested statement and per nested call) stays small.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private void ExecAssign(AssignStmt a, Frame f, CodeMap cm)
    {
        var value = EvalExpr(a.Value, f, cm);
        if (a.Type is { } annotation)
        {
            // `x: int = 1` checks the value against the annotation at run time.
            var ty = TypeOf(annotation, f, cm);
            if (!ty.Matches(value))
            {
                throw new StarlarkException(
                    $"Value `{Repr.Of(value)}` of type `{Types.Name(value)}` does not match the type annotation `{ty}` for assignment");
            }
        }
        Assign(a.Target, value, f, cm);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Flow ExecFor(ForStmt fo, Frame f, CodeMap cm)
    {
        var iterable = EvalExpr(fo.Over, f, cm);
        foreach (var item in Ops.Iterate(iterable))
        {
            Assign(fo.Variable, item, f, cm);
            var flow = ExecStmt(fo.Body, f, cm);
            if (flow == Flow.Break) break;
            if (flow == Flow.Return) return flow;
        }
        return Flow.Normal;
    }

    private void ExecLoad(LoadStmt l, Frame f)
    {
        if (ExecutionContext.Current is { IsTask: true })
        {
            throw new StarlarkException("`load` cannot run inside a task");
        }
        var module = LoadModule(l.Module.Value);
        foreach (var arg in l.Args)
        {
            string their = arg.Their.Value;
            if (their.StartsWith('_') || !module.TryGet(their, out var v))
            {
                throw new StarlarkException($"Module `{l.Module.Value}` does not export `{their}`");
            }
            f.Vars[arg.Local.Name] = v;
        }
    }

    private Module LoadModule(string id)
    {
        if (_moduleCache.TryGetValue(id, out var cached))
        {
            return cached ?? throw new StarlarkException($"Cycle in load graph: module `{id}` is being loaded");
        }
        // Each level of a load chain holds several interpreter frames, so a long chain is refused before the stack runs out.
        if (_loadDepth >= MaxLoadDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw new StarlarkException($"load() nesting exceeds {MaxLoadDepth} modules or the thread's stack (module `{id}`)");
        }
        string src = SourceLoader?.Invoke(id) ?? StandardLibrary.Read(id) ?? throw new StarlarkException($"Cannot load module `{id}`");
        _moduleCache[id] = null; // mark as in progress, to detect cycles
        var ctx = Ctx;
        var saved = (ctx.Depth, Active: ctx.Active.ToArray());
        ctx.Depth = 0;
        ctx.Active.Clear();
        _loadDepth++;
        bool ok = false;
        // A success flag instead of catch-and-rethrow: a rethrow at every level would run its handler on top of the deep stack.
        try
        {
            var m = Execute(id, src);
            _moduleCache[id] = m;
            ok = true;
            return m;
        }
        finally
        {
            _loadDepth--;
            if (!ok) _moduleCache.Remove(id);
            ctx.Depth = saved.Depth;
            ctx.Active.Clear();
            foreach (var x in saved.Active) ctx.Active.Add(x);
        }
    }

    /// <summary>The longest chain of modules loading modules that one run may have.</summary>
    public const int MaxLoadDepth = 200;

    private int _loadDepth;

    // ------------------------------------------------------------------ assignment

    private void Assign(AssignTarget target, object? value, Frame f, CodeMap cm)
    {
        StackGuard.CheckSyntax();
        switch (target)
        {
            case IdentTarget id:
                f.Vars[id.Ident.Name] = value;
                break;
            case TupleTarget t:
            {
                // A list, tuple, dict, set or range knows its length, so a mismatch is reported without expanding it.
                if (Ops.KnownLength(value) is { } known && known != t.Items.Count)
                {
                    throw new StarlarkException(known < t.Items.Count
                        ? $"Too few values to unpack (got {known}, expected {t.Items.Count}): length mismatch"
                        : $"Too many values to unpack (got {known}, expected {t.Items.Count}): length mismatch");
                }
                var items = Ops.Materialize(value);
                if (items.Count != t.Items.Count)
                {
                    throw new StarlarkException(items.Count < t.Items.Count
                        ? $"Too few values to unpack (got {items.Count}, expected {t.Items.Count}): length mismatch"
                        : $"Too many values to unpack (got {items.Count}, expected {t.Items.Count}): length mismatch");
                }
                for (int i = 0; i < items.Count; i++) Assign(t.Items[i], items[i], f, cm);
                break;
            }
            case IndexTarget ix:
                Ops.SetIndex(EvalExpr(ix.Target, f, cm), EvalExpr(ix.Index, f, cm), value);
                break;
            case DotTarget d:
            {
                var owner = EvalExpr(d.Target, f, cm);
                if (owner is StarModule) throw new StarlarkException(StarModule.CannotAssign(d.Field.Value));
                throw new StarlarkException(
                    $"Cannot assign to field `{d.Field.Value}` of a value of type '{Types.Name(owner)}': not supported");
            }
        }
    }

    private void AssignModify(AssignModifyStmt m, Frame f, CodeMap cm)
    {
        // `x += y` on a list extends it in place; `|=`, `&=`, `-=`, `^=` on dicts and sets update them in place.
        object? Combine(object? old, object? rhs)
        {
            switch (m.Op)
            {
                case Syntax.AssignOp.Add when old is StarList list:
                    list.AddRange(Ops.Materialize(rhs));
                    return list;
                case Syntax.AssignOp.BitOr when old is StarDict d && rhs is StarDict other:
                    foreach (var kv in other.Entries.ToList()) d.Set(kv.Key, kv.Value);
                    return d;
                case Syntax.AssignOp.BitOr when old is StarSet s && rhs is StarSet other:
                    foreach (var x in other.Items.ToList()) s.Add(x);
                    return s;
                case Syntax.AssignOp.BitAnd when old is StarSet s && rhs is StarSet other:
                    foreach (var x in s.Items.ToList()) if (!other.Contains(x)) s.Remove(x);
                    return s;
                case Syntax.AssignOp.Subtract when old is StarSet s && rhs is StarSet other:
                    foreach (var x in other.Items.ToList()) s.Remove(x);
                    return s;
                case Syntax.AssignOp.BitXor when old is StarSet s && rhs is StarSet other:
                    foreach (var x in other.Items.ToList()) { if (s.Contains(x)) s.Remove(x); else s.Add(x); }
                    return s;
            }
            return Ops.Binary(ToBinOp(m.Op), old, rhs);
        }

        switch (m.Target)
        {
            case IdentTarget id:
            {
                var old = Lookup(id.Ident.Name, f);
                f.Vars[id.Ident.Name] = Combine(old, EvalExpr(m.Value, f, cm));
                break;
            }
            case IndexTarget ix:
            {
                // The target's subexpressions are evaluated exactly once, before the right-hand side.
                var obj = EvalExpr(ix.Target, f, cm);
                var idx = EvalExpr(ix.Index, f, cm);
                var old = Ops.Index(obj, idx);
                Ops.SetIndex(obj, idx, Combine(old, EvalExpr(m.Value, f, cm)));
                break;
            }
            case DotTarget d:
            {
                var owner = EvalExpr(d.Target, f, cm);
                if (owner is StarModule) throw new StarlarkException(StarModule.CannotAssign(d.Field.Value));
                throw new StarlarkException(
                    $"Cannot assign to field `{d.Field.Value}` of a value of type '{Types.Name(owner)}': not supported");
            }
            default:
                throw new StarlarkException("Invalid target of augmented assignment");
        }
    }

    private static BinOp ToBinOp(Syntax.AssignOp op) => op switch
    {
        Syntax.AssignOp.Add => BinOp.Add,
        Syntax.AssignOp.Subtract => BinOp.Subtract,
        Syntax.AssignOp.Multiply => BinOp.Multiply,
        Syntax.AssignOp.Divide => BinOp.Divide,
        Syntax.AssignOp.FloorDivide => BinOp.FloorDivide,
        Syntax.AssignOp.Percent => BinOp.Percent,
        Syntax.AssignOp.BitAnd => BinOp.BitAnd,
        Syntax.AssignOp.BitOr => BinOp.BitOr,
        Syntax.AssignOp.BitXor => BinOp.BitXor,
        Syntax.AssignOp.LeftShift => BinOp.LeftShift,
        Syntax.AssignOp.RightShift => BinOp.RightShift,
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };

    // ------------------------------------------------------------------ variables

    private object? Lookup(string name, Frame f)
    {
        for (var fr = f; fr is not null; fr = fr.Parent)
        {
            // A name that is bound is always one of the frame's locals, so try the value first: one probe in the common case.
            if (fr.Vars.TryGetValue(name, out var v)) return v;
            if (!fr.Locals.Contains(name)) continue;
            throw new StarlarkException(
                $"{(fr.IsModule ? "Global" : "Local")} variable `{name}` referenced before assignment");
        }
        if (_universe.TryGetValue(name, out var u)) return u;
        throw new StarlarkException($"Variable `{name}` not found");
    }

    // ------------------------------------------------------------------ functions

    private StarFunction MakeFunction(string name, object decl, IReadOnlyList<Syntax.Parameter> parameters, Stmt? body,
        Expr? lambdaBody, Frame f, CodeMap cm)
    {
        var defs = DefParams.Unpack(parameters, cm);
        var defaults = defs.Params.Select(p => p.Default is null ? Missing.Value : EvalExpr(p.Default, f, cm)).ToArray();
        var locals = new HashSet<string>(parameters.Where(p => p.Name is not null).Select(p => p.Name!.Name));
        if (body is not null) LocalCollector.Collect(body, locals);

        // Annotations are ordinary expressions evaluated when the `def` runs, then compiled to types.
        var paramTypes = defs.Params.Select(p => p.Type is null ? null : TypeOf(p.Type, f, cm)).ToArray();
        Ty? returnType = (decl as DefStmt)?.ReturnType is { } rt ? TypeOf(rt, f, cm) : null;
        // A default that violates its own annotation is an error at definition time, even if never used.
        for (int i = 0; i < paramTypes.Length; i++)
        {
            if (paramTypes[i] is { } pt && defaults[i] is not Missing && !pt.Matches(defaults[i]))
            {
                Annotations.Check(pt, defaults[i], "argument", defs.Params[i].Ident.Name);
            }
        }
        return new StarFunction(name, decl, defs, body, lambdaBody, defaults, f, locals, this, cm)
        {
            ParamTypes = paramTypes,
            ReturnType = returnType,
        };
    }

    /// <summary>Evaluate an annotation expression and turn the result into a type.</summary>
    private Ty TypeOf(TypeExpr annotation, Frame f, CodeMap cm)
    {
        try
        {
            return TypeEval.ToTy(EvalExpr(annotation.Expr, f, cm));
        }
        catch (StarlarkException e) when (e.AttachLocation(annotation.Span, cm))
        {
            throw;
        }
    }

    internal sealed class Missing
    {
        public static readonly Missing Value = new();
    }

    /// <summary>A call of a script function: from a running script it is an ordinary call; from the host it is a new run.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal object? CallFromAnywhere(StarFunction fn, IReadOnlyList<object?> args, IReadOnlyList<KeyValuePair<string, object?>> kwargs) =>
        ExecutionContext.Current is not null || _scriptStackSize == 0 ? CallFunction(fn, args, kwargs) : CallFromHost(fn, args, kwargs);

    // Separate from CallFromAnywhere so the closure is only allocated for a host call on a script stack, not on every call.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private object? CallFromHost(StarFunction fn, IReadOnlyList<object?> args, IReadOnlyList<KeyValuePair<string, object?>> kwargs) =>
        OnScriptStack(() => CallFunction(fn, args, kwargs));

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // once per nested call: see EvalExpr
    internal object? CallFunction(StarFunction fn, IReadOnlyList<object?> args, IReadOnlyList<KeyValuePair<string, object?>> kwargs)
    {
        // A function of a frozen module called from a thread that is not running a script gets its own run state.
        using var scope = ExecutionContext.EnterRun(this);
        var ctx = Ctx;
        if (fn.Code is not null)
        {
            return Vm.Vm.CallFunction(this, ctx, fn, args, kwargs);
        }
        bool recursion = Dialect.EnableRecursion;
        int limit = MaxCallDepth;
        // A task also has its own fixed cap, low enough to be reached before the stack runs out whether the task runs on a
        // worker thread or inline on the spawner's (smaller) stack, so both modes fail at the same call.
        if (ctx.IsTask && ctx.Depth < limit && ctx.Depth >= Futures.FutureLimits.MaxTaskCallDepth)
        {
            throw new StarlarkException($"Task call depth exceeded: a task's call chain, counting the calls of the code that started it, may be at most {Futures.FutureLimits.MaxTaskCallDepth} deep");
        }
        if (ctx.Depth >= limit || !System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw new StarlarkException(recursion ? $"Starlark stack overflow: more than {ctx.Depth} nested calls" : "Maximum call depth exceeded");
        }
        // Without recursion, a function already on the stack may not be entered again.
        bool tracked = !recursion;
        if (tracked && !ctx.Active.Add(fn.Decl))
        {
            throw new StarlarkException($"Function `{fn.Name}` was called recursively: recursion is not allowed in Starlark");
        }

        var frame = new Frame(fn.Closure, fn.Locals, isModule: false);
        ctx.Depth++;
        ctx.PushFrame(fn.Name, fn.CodeMap);
        int spawnedBefore = ctx.Spawned.Count;
        try
        {
            BindArguments(fn, args, kwargs, frame);
            CheckParameterTypes(fn, frame);
            object? result;
            if (fn.LambdaBody is not null)
            {
                result = EvalExpr(fn.LambdaBody, frame, fn.CodeMap);
            }
            else
            {
                var flow = ExecStmt(fn.Body!, frame, fn.CodeMap);
                result = flow == Flow.Return ? frame.ReturnValue : null;
            }
            if (fn.ReturnType is { } rt && !rt.Matches(result))
            {
                Annotations.Check(rt, result, "return type");
            }
            if (!ctx.IsTask) Futures.FutureBuiltins.CheckCallCollected(ctx, spawnedBefore);
            return result;
        }
        catch (StarlarkException e) when (e.LeaveFrame(fn.Name))
        {
            throw;   // never reached: the filter always returns false and only records the frame
        }
        finally
        {
            ctx.Depth--;
            ctx.PopFrame();
            if (tracked) ctx.Active.Remove(fn.Decl);
        }
    }

    /// <summary>Check each bound argument against its annotation. <c>*args</c> and <c>**kwargs</c> check every element.</summary>
    private static void CheckParameterTypes(StarFunction fn, Frame frame)
    {
        var types = fn.ParamTypes;
        if (types is null) return;
        var ps = fn.Params.Params;
        for (int i = 0; i < ps.Count; i++)
        {
            if (types[i] is not { } ty) continue;
            var value = frame.Vars[ps[i].Ident.Name];
            string name = ps[i].Ident.Name;
            switch (ps[i].Kind)
            {
                case DefParamKind.Args:
                    foreach (var x in ((StarTuple)value!).Items) Annotations.Check(ty, x, "argument", name);
                    break;
                case DefParamKind.Kwargs:
                    foreach (var v in ((StarDict)value!).Values) Annotations.Check(ty, v, "argument", name);
                    break;
                default:
                    if (!ty.Matches(value)) Annotations.Check(ty, value, "argument", name);
                    break;
            }
        }
    }

    private static void BindArguments(StarFunction fn, IReadOnlyList<object?> args,
        IReadOnlyList<KeyValuePair<string, object?>> kwargs, Frame frame)
    {
        var ps = fn.Params.Params;
        var idx = fn.Params.Indices;

        // Fast path: only positional arguments, no *args or **kwargs. Bind straight into the frame, with no scratch arrays.
        if (kwargs.Count == 0 && idx.Args is null && idx.Kwargs is null && args.Count <= idx.NumPositional)
        {
            for (int i = 0; i < ps.Count; i++)
            {
                object? value;
                if (i < args.Count)
                {
                    value = args[i];
                }
                else if (fn.Defaults[i] is Missing)
                {
                    throw new StarlarkException($"Missing parameter `{ps[i].Ident.Name}` for call to `{fn.Name}`");
                }
                else
                {
                    value = fn.Defaults[i];
                }
                frame.Vars[ps[i].Ident.Name] = value;
            }
            return;
        }

        var bound = new object?[ps.Count];
        var isSet = new bool[ps.Count];

        if (args.Count > idx.NumPositional && idx.Args is null)
        {
            throw new StarlarkException(
                $"Too many positional arguments to `{fn.Name}`: function accepts {idx.NumPositional} positional argument(s), {args.Count} given");
        }
        for (int i = 0; i < Math.Min(args.Count, idx.NumPositional); i++)
        {
            bound[i] = args[i];
            isSet[i] = true;
        }
        if (idx.Args is { } ai)
        {
            bound[ai] = new StarTuple(args.Skip(idx.NumPositional).ToArray());
            isSet[ai] = true;
        }

        StarDict? extra = idx.Kwargs is null ? null : new StarDict();
        HashSet<string>? seen = kwargs.Count > 1 ? [] : null;
        foreach (var (name, value) in kwargs)
        {
            if (seen is not null && !seen.Add(name))
            {
                throw new StarlarkException($"Argument `{name}` of `{fn.Name}` was supplied more than once (repeated named argument)");
            }
            int target = -1;
            for (int i = 0; i < ps.Count; i++)
            {
                if (ps[i].Kind == DefParamKind.Regular && ps[i].Ident.Name == name)
                {
                    target = i;
                    break;
                }
            }
            if (target >= 0 && ps[target].Mode != DefRegularParamMode.PosOnly)
            {
                if (isSet[target])
                {
                    throw new StarlarkException($"Argument `{name}` of `{fn.Name}` was supplied more than once");
                }
                bound[target] = value;
                isSet[target] = true;
            }
            else if (extra is not null)
            {
                extra.Set(name, value);
            }
            else
            {
                throw new StarlarkException($"Unexpected parameter named `{name}` for call to `{fn.Name}`");
            }
        }
        if (idx.Kwargs is { } ki)
        {
            bound[ki] = extra;
            isSet[ki] = true;
        }

        for (int i = 0; i < ps.Count; i++)
        {
            if (!isSet[i])
            {
                if (fn.Defaults[i] is Missing)
                {
                    throw new StarlarkException($"Missing parameter `{ps[i].Ident.Name}` for call to `{fn.Name}`");
                }
                bound[i] = fn.Defaults[i];
            }
            frame.Vars[ps[i].Ident.Name] = bound[i];
        }
    }

    /// <summary>Call any callable value from native code.</summary>
    public object? CallValue(object? callee, IReadOnlyList<object?> args, IReadOnlyList<KeyValuePair<string, object?>>? kwargs = null)
    {
        if (callee is ICallable c)
        {
            return OnScriptStack(() =>
            {
                using var scope = ExecutionContext.EnterRun(this);
                var result = c.Call(this, args, kwargs ?? []);
                if (scope.IsOutermost) Futures.FutureBuiltins.CheckAllCollected(Ctx);
                return result;
            });
        }
        throw new StarlarkException($"Operation `call()` not supported on type '{Types.Name(callee)}': not callable");
    }

    // ------------------------------------------------------------------ expressions

    /// <summary>
    /// The error for a thread that is about to run out of stack while evaluating. Inside a function call it is reported as
    /// Go reports deep recursion ("Starlark stack overflow"), since that is almost always the cause; at the top level it can
    /// only be deeply nested code on a small stack.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static StarlarkException OutOfStack() => Ctx.Depth > 0
        ? new StarlarkException($"Starlark stack overflow: the thread ran out of stack after {Ctx.Depth} nested calls")
        : new StarlarkException("Program is nested too deeply: excessive nesting for the remaining stack of this thread");

    // The methods on the evaluator's recursive path are marked AggressiveOptimization: they are compiled optimized on first
    // use instead of starting as unoptimized ("tier 0") code, whose frames are several times larger. Without it, the first
    // run of a deeply nested program (a call or list nested 1000 deep, the parser's limit) would need about 1.7 KB of stack
    // per level and not fit in an ordinary 1 MB thread; optimized, it needs about 400 bytes.

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private object? EvalExpr(Expr expr, Frame f, CodeMap cm)
    {
        Step();
        // The parser bounds nesting at 1000 levels, but nesting inside calls adds up (MaxCallDepth counts calls only) and a
        // host may run scripts on a small thread stack; an ordinary error is better than a crash.
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack()) throw OutOfStack();
        try
        {
            return EvalInner(expr, f, cm);
        }
        catch (StarlarkException e) when (e.AttachLocation(expr.Span, cm))
        {
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private object? EvalInner(Expr expr, Frame f, CodeMap cm)
    {
        switch (expr)
        {
            case IdentExpr id:
                return Lookup(id.Name, f);
            case IntLiteral i:
                return i.Value.Value;
            case FloatLiteral fl:
                return fl.Value;
            case StringLiteral s:
                return s.Value;
            case BytesLiteral b:
                return new StarBytes(b.Value);
            case EllipsisLiteral:
                // Only meaningful inside a type, as in `tuple[int, ...]`.
                return EllipsisMarker.Instance;

            case TupleExpr t:
                return EvalTuple(t, f, cm);
            case ListExpr l:
                return EvalList(l, f, cm);
            case DictExpr d:
                return EvalDict(d, f, cm);

            case NotExpr n:
                return !Types.Truthy(EvalExpr(n.Operand, f, cm));
            case MinusExpr m:
                return Ops.Negate(EvalExpr(m.Operand, f, cm));
            case PlusExpr p:
                return Ops.Plus(EvalExpr(p.Operand, f, cm));
            case BitNotExpr bn:
                return Ops.BitNot(EvalExpr(bn.Operand, f, cm));

            case BinaryExpr bin:
                return EvalBinary(bin, f, cm);

            case IfExpr ie:
                return EvalExpr(Types.Truthy(EvalExpr(ie.Condition, f, cm)) ? ie.IfTrue : ie.IfFalse, f, cm);

            case DotExpr dot:
                return Methods.GetAttr(EvalExpr(dot.Target, f, cm), dot.Field.Value);

            case IndexExpr ix:
                return EvalIndex(ix, f, cm);
            case Index2Expr ix2:
                return EvalIndex2(ix2, f, cm);
            case SliceExpr sl:
                return EvalSlice(sl, f, cm);

            case CallExpr call:
                return EvalCall(call, f, cm);

            case LambdaExpr lam:
                return MakeFunction("lambda", lam, lam.Parameters, null, lam.Body, f, cm);

            case ListComprehension lc:
                return EvalListComprehension(lc, f, cm);
            case DictComprehension dc:
                return EvalDictComprehension(dc, f, cm);

            case FStringExpr fs:
                return EvalFString(fs, f, cm);
        }
        throw new InvalidOperationException(expr.GetType().Name);
    }

    // The cases below have their own methods so that EvalInner, whose frame is on the stack once per level of nesting, stays
    // small: a nested list or call 1000 deep (the parser's limit) must fit in an ordinary 1 MB thread stack. Some also use
    // lambdas, which would make the compiler allocate a closure object on entry to EvalInner (it creates a method's capture
    // object before its first statement). NoInlining keeps the JIT from folding them back in.

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private StarDict EvalDict(DictExpr d, Frame f, CodeMap cm)
    {
        var dict = new StarDict();
        foreach (var (k, v) in d.Entries)
        {
            var key = EvalExpr(k, f, cm);
            if (dict.ContainsKey(key)) throw DuplicateKey(key);
            dict.Set(key, EvalExpr(v, f, cm));
        }
        return dict;
    }

    private static StarlarkException DuplicateKey(object? key) => new($"Duplicate dictionary key `{Repr.Of(key)}`");

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private object?EvalIndex(IndexExpr ix, Frame f, CodeMap cm)
    {
        var target = EvalExpr(ix.Target, f, cm);
        var index = EvalExpr(ix.Index, f, cm);
        return TypeEval.IsParametrizable(target) ? TypeEval.Parametrize(target, index) : Ops.Index(target, index);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private object?EvalIndex2(Index2Expr ix2, Frame f, CodeMap cm)
    {
        var target = EvalExpr(ix2.Target, f, cm);
        var pair = new StarTuple([EvalExpr(ix2.First, f, cm), EvalExpr(ix2.Second, f, cm)]);
        return TypeEval.IsParametrizable(target) ? TypeEval.Parametrize(target, pair) : Ops.Index(target, pair);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private object?EvalSlice(SliceExpr sl, Frame f, CodeMap cm) =>
        Ops.Slice(
            EvalExpr(sl.Target, f, cm),
            sl.Start is null ? null : EvalExpr(sl.Start, f, cm),
            sl.Stop is null ? null : EvalExpr(sl.Stop, f, cm),
            sl.Step is null ? null : EvalExpr(sl.Step, f, cm));

    // The cases below use lambdas. They live in their own methods so that EvalInner, which runs for every node, does not
    // allocate a closure object on entry (the C# compiler creates a method's capture object before its first statement).

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private StarTuple EvalTuple(TupleExpr t, Frame f, CodeMap cm)
    {
        var items = new object?[t.Items.Count];
        for (int i = 0; i < items.Length; i++) items[i] = EvalExpr(t.Items[i], f, cm);
        return new StarTuple(items);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private StarList EvalList(ListExpr l, Frame f, CodeMap cm)
    {
        var items = new List<object?>(l.Items.Count);
        for (int i = 0; i < l.Items.Count; i++) items.Add(EvalExpr(l.Items[i], f, cm));
        return new StarList(items);
    }

    private StarList EvalListComprehension(ListComprehension lc, Frame f, CodeMap cm)
    {
        var result = new List<object?>();
        RunComprehension(lc.First, lc.Rest, f, cm, inner => result.Add(EvalExpr(lc.Item, inner, cm)));
        return new StarList(result);
    }

    private StarDict EvalDictComprehension(DictComprehension dc, Frame f, CodeMap cm)
    {
        var dict = new StarDict();
        RunComprehension(dc.First, dc.Rest, f, cm, inner => dict.Set(EvalExpr(dc.Key, inner, cm), EvalExpr(dc.Value, inner, cm)));
        return dict;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private string EvalFString(FStringExpr fs, Frame f, CodeMap cm)
    {
        var values = new List<object?>(fs.Expressions.Count);
        for (int i = 0; i < fs.Expressions.Count; i++) values.Add(EvalExpr(fs.Expressions[i], f, cm));
        return StringFormat.Format(fs.Format, values, []);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private object? EvalBinary(BinaryExpr bin, Frame f, CodeMap cm)
    {
        // A chain such as `1 + 2 + 3` is `(1 + 2) + 3`: it nests on the left, one level per operator, and generated code
        // can make it thousands long. It is evaluated with a loop from the innermost operator out, so its length costs no
        // stack. Each inner operator is still a node of its own: it counts a step and is where its own errors are reported.
        if (bin.Left is not BinaryExpr) return EvalBinaryStep(bin, EvalExpr(bin.Left, f, cm), f, cm);
        var chain = bin.LeftChain;
        var value = EvalExpr(chain[0].Left, f, cm);
        for (int i = 0; i < chain.Count - 1; i++)
        {
            var inner = chain[i];
            Step();
            try
            {
                value = EvalBinaryStep(inner, value, f, cm);
            }
            catch (StarlarkException e) when (e.AttachLocation(inner.Span, cm))
            {
                throw;
            }
        }
        return EvalBinaryStep(bin, value, f, cm);
    }

    /// <summary>Applies <paramref name="bin"/>'s operator to its already-evaluated left operand.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private object? EvalBinaryStep(BinaryExpr bin, object? left, Frame f, CodeMap cm)
    {
        switch (bin.Op)
        {
            // Short-circuit, returning the deciding operand rather than a bool.
            case BinOp.And:
                return Types.Truthy(left) ? EvalExpr(bin.Right, f, cm) : left;
            case BinOp.Or:
                return Types.Truthy(left) ? left : EvalExpr(bin.Right, f, cm);
        }
        return Ops.Binary(bin.Op, left, EvalExpr(bin.Right, f, cm));
    }

    private void RunComprehension(ForClause first, IReadOnlyList<Clause> rest, Frame outer, CodeMap cm, Action<Frame> body)
    {
        // The first iterable is evaluated in the enclosing scope; loop variables live in a new scope.
        var names = new HashSet<string>();
        CollectTargetNames(first.Variable, names);
        foreach (var c in rest)
        {
            if (c is ForClauseClause fc) CollectTargetNames(fc.For.Variable, names);
        }
        var scope = new Frame(outer, names, isModule: false);

        void Run(ForClause clause, int clauseIndex, bool isFirst)
        {
            var iterable = EvalExpr(clause.Over, isFirst ? outer : scope, cm);
            foreach (var item in Ops.Iterate(iterable))
            {
                Assign(clause.Variable, item, scope, cm);
                Step(clauseIndex);
            }
        }

        void Step(int i)
        {
            for (; i < rest.Count; i++)
            {
                switch (rest[i])
                {
                    case IfClause ic:
                        if (!Types.Truthy(EvalExpr(ic.Condition, scope, cm))) return;
                        break;
                    case ForClauseClause fc:
                        Run(fc.For, i + 1, isFirst: false);
                        return;
                }
            }
            body(scope);
        }

        Run(first, 0, isFirst: true);
    }

    internal static void CollectTargetNames(AssignTarget t, HashSet<string> names) =>
        t.VisitLvalue(id => names.Add(id.Name));

    // ------------------------------------------------------------------ calls

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private object? EvalCall(CallExpr call, Frame f, CodeMap cm)
    {
        var callee = EvalExpr(call.Function, f, cm);
        var args = new List<object?>(call.Args.Count);
        List<KeyValuePair<string, object?>>? kwargs = null;
        foreach (var a in call.Args)
        {
            switch (a)
            {
                case PositionalArgument p:
                    args.Add(EvalExpr(p.Value, f, cm));
                    break;
                case NamedArgument n:
                    (kwargs ??= []).Add(new(n.Name.Value, EvalExpr(n.Value, f, cm)));
                    break;
                case StarArgument s:
                    args.AddRange(Ops.Materialize(EvalExpr(s.Value, f, cm)));
                    break;
                case StarStarArgument ss:
                {
                    if (EvalExpr(ss.Value, f, cm) is not StarDict d)
                    {
                        throw new StarlarkException("Argument after ** must be a dictionary");
                    }
                    foreach (var kv in d.Entries)
                    {
                        if (kv.Key is not string key)
                        {
                            throw new StarlarkException("Dictionary keys passed with ** must be strings");
                        }
                        (kwargs ??= []).Add(new(key, kv.Value));
                    }
                    break;
                }
            }
        }
        if (callee is not ICallable c)
        {
            throw new StarlarkException($"Operation `call()` not supported on type '{Types.Name(callee)}': not callable");
        }
        Ctx.NoteCall(call.Span, cm);   // so a ScriptThread can say where each frame is
        return c.Call(this, args, kwargs ?? NoKwargs);
    }

    private static readonly List<KeyValuePair<string, object?>> NoKwargs = [];
}

/// <summary>Finds the names a function body binds locally: assignment targets, loop variables, nested defs, loads.</summary>
internal static class LocalCollector
{
    public static void Collect(Stmt stmt, HashSet<string> locals)
    {
        StackGuard.CheckSyntax();
        switch (stmt)
        {
            case AssignStmt a:
                Interpreter.CollectTargetNames(a.Target, locals);
                break;
            case AssignModifyStmt m:
                Interpreter.CollectTargetNames(m.Target, locals);
                break;
            case ForStmt f:
                Interpreter.CollectTargetNames(f.Variable, locals);
                break;
            case DefStmt d:
                locals.Add(d.Name.Name);
                return; // don't look inside the nested function
            case LoadStmt l:
                foreach (var arg in l.Args) locals.Add(arg.Local.Name);
                break;
        }
        stmt.VisitStmt(s => Collect(s, locals));
    }
}
