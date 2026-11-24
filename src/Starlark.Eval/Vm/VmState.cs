using System.Runtime.CompilerServices;
using Starlark.Syntax;

namespace Starlark.Eval.Vm;

/// <summary>Synchronous result returned directly by a VM-aware builtin or async load resumption.</summary>
internal sealed record ValueResult(StarVal Value, bool SkipPush = false);

/// <summary>
/// Request from a builtin (such as <c>sorted(key=)</c>, <c>min(key=)</c>, <c>max(key=)</c>) for the VM loop
/// to invoke a Starlark function on the VM heap stack and resume the continuation with its result — avoiding C# recursion.
/// </summary>
internal sealed record CallScriptRequest(
    StarFunction Callee,
    StarVal[] Args,
    Func<StarVal, BuiltinOutcome> Resume);

/// <summary>
/// Request from a builtin (<c>future.get()</c>, <c>all_of()</c>, <c>first_of()</c>, or an async host call)
/// to cooperatively suspend the VM heap stack, <c>await</c> <see cref="Pending"/>, and resume with <see cref="Resume"/>.
/// </summary>
internal sealed record AwaitTaskRequest(
    Task Pending,
    Func<BuiltinOutcome> Resume);

/// <summary>
/// C# 15 discriminated union for VM-aware builtin outcomes: a direct value, a heap-stack callback request,
/// or a cooperative async suspension point.
/// </summary>
internal union BuiltinOutcome(ValueResult, CallScriptRequest, AwaitTaskRequest);

/// <summary>A builtin that can participate in heap-frame callback continuations and async VM suspension.</summary>
internal interface IVmBuiltin
{
    BuiltinOutcome InvokeVm(Interpreter interp, ExecutionContext ctx, bool allowAsync,
        IReadOnlyList<object?> args, IReadOnlyList<KeyValuePair<string, object?>> kwargs);
}

/// <summary>Active callback continuation stored on the VM continuation stack.</summary>
internal readonly record struct VmContinuation(int CallerFrameDepth, Func<StarVal, BuiltinOutcome> Resume);

/// <summary>
/// One activation record on the VM's heap-allocated call stack (<see cref="VmState.Frames"/>).
/// Stored by value in a growable array so Starlark calls allocate zero heap objects.
/// </summary>
internal struct VmFrame
{
    public CodeObject Code;
    public StarVal[] ModuleGlobals;
    public VmCell[]? Cells;
    public VmCell[]? FreeVars;
    public StarFunction? Function;

    /// <summary>Start index of this frame's local slots inside <see cref="VmState.Stack"/>.</summary>
    public int LocalsBase;

    /// <summary>Start index of this frame's operand evaluation stack inside <see cref="VmState.Stack"/>.</summary>
    public int StackBase;

    /// <summary>Current stack pointer (index of next free slot in <see cref="VmState.Stack"/>) when suspended or calling.</summary>
    public int Sp;

    /// <summary>Current bytecode offset (spilled on call, yield, or error).</summary>
    public int Pc;

    /// <summary>Depth of <see cref="VmState.Iterators"/> when this frame was entered, for guaranteed cleanup.</summary>
    public int IterBase;

    /// <summary>Number of uncollected futures in <see cref="ExecutionContext.Spawned"/> on entry, checked at <c>Return</c>.</summary>
    public int SpawnedBefore;

    /// <summary>Function declaration tracked in <see cref="ExecutionContext.Active"/> when recursion is disabled.</summary>
    public object? TrackedDecl;

    /// <summary>True when this frame is executing a module pushed by <see cref="Opcode.Load"/>.</summary>
    public bool IsLoadFrame;

    /// <summary>Module identifier being loaded when <see cref="IsLoadFrame"/> is true.</summary>
    public string? LoadModuleId;

    /// <summary>Bindings to apply to the caller frame once the loaded module finishes.</summary>
    public LoadSpec? PendingLoadSpec;

    /// <summary>Caller's saved call depth while executing a loaded module.</summary>
    public int SavedDepth;

    /// <summary>Caller's saved active-recursion set while executing a loaded module.</summary>
    public object[]? SavedActive;

    /// <summary>True when this frame was pushed by a <see cref="CallScriptRequest"/> continuation.</summary>
    public bool IsContinuationCall;

    /// <summary>Returns a <see cref="ExecutionContext.LiveFrame"/> snapshot for <see cref="ScriptThread"/> inspection.</summary>
    public readonly ExecutionContext.LiveFrame ToLiveFrame() => new()
    {
        Name = Code.Name,
        Map = Code.CodeMap,
        Span = Code.SpanForPc(Math.Max(0, Pc - 1)),
    };
}

/// <summary>
/// Compact value-type iterator on <see cref="VmState.Iterators"/>. Uses allocation-free fast paths for
/// 64-bit <see cref="StarRange"/>, <see cref="StarList"/>, and <see cref="StarTuple"/>, preserving
/// <c>FUT-PRE-003</c> (never writing to frozen containers).
/// </summary>
internal struct VmIterator
{
    private enum Kind : byte { Empty = 0, Int64Range = 1, List = 2, Tuple = 3, Enumerator = 4 }

    private Kind _kind;
    private long _cur;
    private long _stop;
    private long _step;
    private int _index;
    private StarList? _list;
    private object?[]? _tupleItems;
    private bool _locked;
    private IEnumerator<object?>? _enumerator;

    public static VmIterator Create(StarVal iterable)
    {
        switch (iterable.Ref)
        {
            case StarRange r when r.Start >= long.MinValue && r.Start <= long.MaxValue
                && r.Stop >= long.MinValue && r.Stop <= long.MaxValue
                && r.Step >= long.MinValue && r.Step <= long.MaxValue:
                return new VmIterator
                {
                    _kind = Kind.Int64Range,
                    _cur = (long)r.Start,
                    _stop = (long)r.Stop,
                    _step = (long)r.Step,
                };

            case StarList l:
                bool lockList = !l.Frozen;
                if (lockList) l.BeginIter();
                return new VmIterator
                {
                    _kind = Kind.List,
                    _list = l,
                    _index = 0,
                    _locked = lockList,
                };

            case StarTuple t:
                return new VmIterator
                {
                    _kind = Kind.Tuple,
                    _tupleItems = t.Items,
                    _index = 0,
                };

            default:
                return new VmIterator
                {
                    _kind = Kind.Enumerator,
                    _enumerator = Ops.Iterate(iterable.ToObject()).GetEnumerator(),
                };
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static VmIterator CreateInt64Range(long start, long stop, long step) => new()
    {
        _kind = Kind.Int64Range,
        _cur = start,
        _stop = stop,
        _step = step,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext(out StarVal current)
    {
        switch (_kind)
        {
            case Kind.Int64Range:
                if (_step > 0 ? _cur < _stop : _cur > _stop)
                {
                    current = StarVal.FromInt64(_cur);
                    // Guard against signed overflow when stepping past the last element.
                    long next = unchecked(_cur + _step);
                    if (_step > 0 ? next < _cur : next > _cur) _kind = Kind.Empty;
                    else _cur = next;
                    return true;
                }
                current = default;
                return false;

            case Kind.List:
                if (_index < _list!.Count)
                {
                    current = _list.GetVal(_index++);
                    return true;
                }
                current = default;
                return false;

            case Kind.Tuple:
                if (_index < _tupleItems!.Length)
                {
                    current = StarVal.FromObject(_tupleItems[_index++]);
                    return true;
                }
                current = default;
                return false;

            case Kind.Enumerator:
                if (_enumerator!.MoveNext())
                {
                    current = StarVal.FromObject(_enumerator.Current);
                    return true;
                }
                current = default;
                return false;

            default:
                current = default;
                return false;
        }
    }

    public void Close()
    {
        if (_locked && _list is not null)
        {
            _list.EndIter();
            _locked = false;
        }
        _enumerator?.Dispose();
        this = default;
    }
}

/// <summary>
/// Per-<see cref="ExecutionContext"/> VM stacks and scratch buffers. Never shared across threads and never stored
/// in <see cref="ThreadStaticAttribute"/> fields, so both concurrent futures workers and inline tasks stay isolated.
/// </summary>
internal sealed class VmState
{
    public StarVal[] Stack = new StarVal[256];
    public VmFrame[] Frames = new VmFrame[16];
    public int FrameCount;
    public VmIterator[] Iterators = new VmIterator[16];
    public int IterCount;
    public Stack<VmContinuation> Continuations = new();

    /// <summary>
    /// Ensures <see cref="Stack"/> can hold up to <paramref name="needed"/> slots, charging <see cref="MemoryBudget"/>
    /// before growing so runaway recursion cannot bypass the memory budget.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EnsureStack(int needed)
    {
        if (needed <= Stack.Length) return;
        GrowStack(needed);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowStack(int needed)
    {
        int newSize = Stack.Length;
        while (newSize < needed)
        {
            newSize = checked(newSize * 2);
        }
        MemoryBudget.CheckElements(newSize, 16);
        Array.Resize(ref Stack, newSize);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EnsureFrame(int needed)
    {
        if (needed <= Frames.Length) return;
        GrowFrames(needed);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowFrames(int needed)
    {
        int newSize = Frames.Length;
        while (newSize < needed) newSize = checked(newSize * 2);
        MemoryBudget.CheckElements(newSize, 128);
        Array.Resize(ref Frames, newSize);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EnsureIterator(int needed)
    {
        if (needed <= Iterators.Length) return;
        GrowIterators(needed);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowIterators(int needed)
    {
        int newSize = Iterators.Length;
        while (newSize < needed) newSize = checked(newSize * 2);
        Array.Resize(ref Iterators, newSize);
    }

    public void CloseIteratorsDownTo(int target)
    {
        while (IterCount > target)
        {
            Iterators[--IterCount].Close();
        }
    }
}
