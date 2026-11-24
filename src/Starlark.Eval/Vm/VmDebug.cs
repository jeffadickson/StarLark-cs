using System.Text;
using Starlark.Syntax;

namespace Starlark.Eval.Vm;

/// <summary>Execution stepping command returned by <see cref="IVmDebugger.OnBreak"/>.</summary>
public enum VmStepMode
{
    /// <summary>Resume normal execution until the next breakpoint.</summary>
    Continue,
    /// <summary>Break on the next source line, stepping into function calls.</summary>
    StepInto,
    /// <summary>Break on the next source line in the current or an outer frame.</summary>
    StepOver,
    /// <summary>Break once the current frame returns to its caller.</summary>
    StepOut,
}

/// <summary>Immutable snapshot of one live call frame exposed to <see cref="IVmDebugger"/>.</summary>
public sealed record VmDebugFrame(
    string Function,
    string FileName,
    int Line,
    int Column,
    IReadOnlyDictionary<string, object?> Locals);

/// <summary>Live inspection context handed to <see cref="IVmDebugger.OnBreak"/>.</summary>
public sealed class VmDebugContext
{
    public string FileName { get; }
    public int Line { get; }
    public int Column { get; }
    public string Function { get; }
    public int CallDepth { get; }
    public long Steps { get; }
    public IReadOnlyList<VmDebugFrame> Frames { get; }

    internal VmDebugContext(string fileName, int line, int column, string function, int callDepth, long steps, IReadOnlyList<VmDebugFrame> frames)
    {
        FileName = fileName;
        Line = line;
        Column = column;
        Function = function;
        CallDepth = callDepth;
        Steps = steps;
        Frames = frames;
    }
}

/// <summary>
/// Optional debugger hook attached to <see cref="Interpreter.Debugger"/>. Zero overhead when null.
/// </summary>
public interface IVmDebugger
{
    /// <summary>
    /// Fast predicate checked on each line change to decide whether to materialize <see cref="VmDebugContext"/>
    /// and call <see cref="OnBreak"/>.
    /// </summary>
    bool ShouldBreak(string fileName, int line, int callDepth);

    /// <summary>Called when a breakpoint or step condition triggers; returns the next stepping mode.</summary>
    VmStepMode OnBreak(VmDebugContext context);
}

/// <summary>
/// Built-in breakpoint/stepping helper implementing <see cref="IVmDebugger"/> for easy host integration and testing.
/// </summary>
public sealed class VmDebugger : IVmDebugger
{
    private readonly HashSet<(string File, int Line)> _breakpoints = [];
    private VmStepMode _mode = VmStepMode.Continue;
    private int _stepTargetDepth = -1;
    private readonly Func<VmDebugContext, VmStepMode> _handler;

    public VmDebugger(Func<VmDebugContext, VmStepMode> handler) => _handler = handler;

    /// <summary>Adds a breakpoint at 1-based <paramref name="line"/> in <paramref name="fileName"/>.</summary>
    public void AddBreakpoint(string fileName, int line) => _breakpoints.Add((fileName, line));

    /// <summary>Removes a breakpoint.</summary>
    public bool RemoveBreakpoint(string fileName, int line) => _breakpoints.Remove((fileName, line));

    /// <summary>Sets the initial stepping mode (for example <see cref="VmStepMode.StepInto"/> to pause on line 1).</summary>
    public void SetMode(VmStepMode mode, int targetDepth = -1)
    {
        _mode = mode;
        _stepTargetDepth = targetDepth;
    }

    public bool ShouldBreak(string fileName, int line, int callDepth)
    {
        if (_breakpoints.Contains((fileName, line))) return true;
        return _mode switch
        {
            VmStepMode.StepInto => true,
            VmStepMode.StepOver => callDepth <= _stepTargetDepth,
            VmStepMode.StepOut => callDepth < _stepTargetDepth,
            _ => false,
        };
    }

    public VmStepMode OnBreak(VmDebugContext context)
    {
        _mode = _handler(context);
        _stepTargetDepth = context.CallDepth;
        return _mode;
    }
}

/// <summary>
/// Sampling / step-counting profiler attached to <see cref="Interpreter.Profiler"/>.
/// Records per-function and per-stack step counts and exports Brendan Gregg folded stacks for flamegraph tools.
/// </summary>
public sealed class VmProfiler
{
    private readonly Dictionary<string, long> _functionSteps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _functionCalls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _foldedStacks = new(StringComparer.Ordinal);
    private readonly int _sampleEvery;
    private int _countdown;

    /// <summary>Creates a profiler sampling folded stacks every <paramref name="sampleEvery"/> VM instructions.</summary>
    public VmProfiler(int sampleEvery = 1)
    {
        _sampleEvery = Math.Max(1, sampleEvery);
        _countdown = _sampleEvery;
    }

    /// <summary>Total VM steps executed inside each function (<c>file:function</c>).</summary>
    public IReadOnlyDictionary<string, long> FunctionSteps => _functionSteps;

    /// <summary>Total calls into each Starlark function (<c>file:function</c>).</summary>
    public IReadOnlyDictionary<string, long> FunctionCalls => _functionCalls;

    /// <summary>Folded stack counts (<c>f1;f2;f3</c> -> steps), compatible with flamegraph.pl / speedscope.</summary>
    public IReadOnlyDictionary<string, long> FoldedStacks => _foldedStacks;

    internal void RecordCall(CodeObject code)
    {
        string key = $"{code.CodeMap.FileName}:{code.Name}";
        _functionCalls[key] = _functionCalls.GetValueOrDefault(key) + 1;
    }

    internal void RecordStep(VmState state, CodeObject current)
    {
        string key = $"{current.CodeMap.FileName}:{current.Name}";
        _functionSteps[key] = _functionSteps.GetValueOrDefault(key) + 1;
        if (--_countdown > 0) return;
        _countdown = _sampleEvery;
        var sb = new StringBuilder();
        for (int i = 0; i < state.FrameCount; i++)
        {
            if (i > 0) sb.Append(';');
            var c = state.Frames[i].Code;
            sb.Append(c.CodeMap.FileName).Append(':').Append(c.Name);
        }
        string stackKey = sb.ToString();
        _foldedStacks[stackKey] = _foldedStacks.GetValueOrDefault(stackKey) + _sampleEvery;
    }

    /// <summary>Renders all recorded samples in folded-stack text format (<c>a;b;c 42</c> per line).</summary>
    public string ToFoldedStacks()
    {
        var sb = new StringBuilder();
        foreach (var (stack, count) in _foldedStacks.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal))
        {
            sb.Append(stack).Append(' ').Append(count).Append('\n');
        }
        return sb.ToString();
    }
}
