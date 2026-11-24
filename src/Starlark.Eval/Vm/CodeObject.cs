using Starlark.Syntax;

namespace Starlark.Eval.Vm;

/// <summary>A single entry in a <see cref="CodeObject"/>'s source location table (sorted by <see cref="Pc"/>).</summary>
internal readonly record struct LineEntry(int Pc, Span Span);

/// <summary>Describes where an enclosing frame obtains a cell to pass into a nested function's <c>FreeVars</c>.</summary>
internal readonly record struct CaptureSource(bool FromEnclosingCell, int Index);

/// <summary>
/// A mutable cell shared between an enclosing function's local slot and one or more nested closures.
/// </summary>
internal sealed class VmCell
{
    public StarVal Value;
}

/// <summary>
/// Immutable, thread-safe compiled bytecode for one module, function, or lambda. Shared across all invocations
/// and across concurrent futures tasks without mutation.
/// </summary>
internal sealed class CodeObject
{
    public required string Name { get; init; }
    public required object Decl { get; init; }
    public required CodeMap CodeMap { get; init; }
    public required byte[] Code { get; init; }
    public required StarVal[] Constants { get; init; }
    public required CodeObject[] NestedCodes { get; init; }

    /// <summary>Total number of non-cell local slots in this frame (parameters + locals + comprehension slots).</summary>
    public required int LocalCount { get; init; }

    /// <summary>Names indexed by local slot (for "referenced before assignment" diagnostics).</summary>
    public required string[] LocalNames { get; init; }

    /// <summary>Number of closure cells allocated when this frame starts.</summary>
    public required int CellCount { get; init; }

    /// <summary>Names indexed by cell index (for diagnostics).</summary>
    public required string[] CellNames { get; init; }

    /// <summary>For each parameter index in <see cref="Params"/>, its target slot (or cell index if <see cref="ParamIsCell"/>).</summary>
    public required int[] ParamSlots { get; init; }

    /// <summary>True when parameter <c>i</c> is captured by an inner closure and therefore stored in a cell.</summary>
    public required bool[] ParamIsCell { get; init; }

    /// <summary>Cells captured from the enclosing non-module frame(s) when constructing a closure for this code object.</summary>
    public required CaptureSource[] Captures { get; init; }

    /// <summary>Names of captured free variables (for diagnostics).</summary>
    public required string[] FreeNames { get; init; }

    /// <summary>Names of module-level globals indexed by global slot (shared across all code objects in the module).</summary>
    public required string[] GlobalNames { get; init; }

    /// <summary>
    /// Module global slot indices read anywhere in this function (or nested functions inside it).
    /// Used by <see cref="Futures.Isolation.Snapshot"/> to snapshot only the globals this function touches.
    /// </summary>
    public required int[] ReferencedGlobalSlots { get; init; }

    /// <summary>Parameter specification for functions/lambdas; null for top-level modules.</summary>
    public DefParams? Params { get; init; }

    /// <summary>Number of parameter defaults pushed before <see cref="Opcode.MakeFunction"/>.</summary>
    public int DefaultCount { get; init; }

    /// <summary>Conservative upper bound on evaluation stack slots needed by this code object.</summary>
    public required int MaxStack { get; init; }

    /// <summary>Maximum nested active iterators in this code object.</summary>
    public required int MaxIterators { get; init; }

    /// <summary>True if this code object is a top-level module body.</summary>
    public bool IsModule { get; init; }

    /// <summary>True if this function captures any local variable from an enclosing non-module frame (O(1) futures check).</summary>
    public bool CapturesEnclosingLocal => Captures.Length > 0;

    /// <summary>Sorted instruction-offset to source-span map; consulted only on errors or <see cref="ScriptThread"/> inspection.</summary>
    public required LineEntry[] LineTable { get; init; }

    /// <summary>Lock-free monomorphic inline caches indexed by <c>icSlot</c> on <see cref="Opcode.GetAttr"/> and <see cref="Opcode.CallMethod"/>.</summary>
    public AttrIcEntry?[] AttrCaches { get; init; } = [];

    /// <summary>Invocation counter used by optional Tier-2 JIT (<see cref="IVmJitCompiler"/>) to detect hot leaf functions.</summary>
    internal int CallCount;

    /// <summary>Set once Tier-2 JIT compilation has been attempted for this code object (whether compiled or ineligible).</summary>
    internal volatile bool JitAttempted;

    /// <summary>Compiled Tier-2 JIT fast-path delegate, or null when interpreted.</summary>
    internal VmJitEntry? JitEntry;

    /// <summary>Returns the source span for instruction offset <paramref name="pc"/>, or null if none was recorded.</summary>
    public Span? SpanForPc(int pc)
    {
        var table = LineTable;
        if (table.Length == 0) return null;
        int lo = 0, hi = table.Length - 1, best = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (table[mid].Pc <= pc)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return best >= 0 ? table[best].Span : null;
    }
}

/// <summary>
/// Immutable monomorphic inline cache entry stored atomically in <see cref="CodeObject.AttrCaches"/>.
/// Immutable reference swaps keep cache updates lock-free and thread-safe across concurrent futures workers.
/// </summary>
internal sealed class AttrIcEntry(Type? targetType, StarRecordType? recordType, int fieldIndex, Method? method)
{
    public Type? TargetType { get; } = targetType;
    public StarRecordType? RecordType { get; } = recordType;
    public int FieldIndex { get; } = fieldIndex;
    public Method? Method { get; } = method;
}

/// <summary>
/// Entry point signature for a Tier-2 JIT-compiled leaf function operating directly on the VM's <see cref="StarVal"/> stack.
/// Returns <c>true</c> if execution completed and wrote <paramref name="result"/>, or <c>false</c> to deoptimize and fall back
/// to the bytecode interpreter loop.
/// </summary>
internal delegate bool VmJitEntry(
    ExecutionContext ctx,
    StarVal[] stack,
    int argStart,
    int argc,
    StarVal[] globals,
    StarVal[]? defaults,
    VmCell[]? freeVars,
    out StarVal result);

/// <summary>
/// Pluggable Tier-2 JIT compiler interface implemented by <c>Starlark.Jit</c> (optional companion assembly).
/// </summary>
public interface IVmJitCompiler
{
    /// <summary>Minimum number of calls before attempting to JIT-compile a hot Starlark function.</summary>
    int HotThreshold { get; }

    /// <summary>Attempts to compile a bytecode function; returns null if the function is not eligible for leaf JIT.</summary>
    internal VmJitEntry? TryCompile(CodeObject code);
}
