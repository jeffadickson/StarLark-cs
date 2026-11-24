using Starlark.Syntax;

namespace Starlark.Eval;

/// <summary>
/// An immutable, thread-safe compiled Starlark module produced by <see cref="Interpreter.Compile(string, string)"/>.
/// Can be executed repeatedly across multiple <see cref="Interpreter"/> instances without re-parsing or re-compiling.
/// </summary>
public sealed class CompiledProgram
{
    internal Vm.CodeObject Code { get; }

    /// <summary>The filename recorded in diagnostics and tracebacks for this program.</summary>
    public string FileName => Code.CodeMap.FileName;

    /// <summary>The dialect used when parsing this program.</summary>
    public Dialect Dialect { get; }

    /// <summary>Whether global reassignment was enabled when compiling this program.</summary>
    public bool AllowGlobalReassign { get; }

    internal CompiledProgram(Vm.CodeObject code, Dialect dialect, bool allowGlobalReassign)
    {
        Code = code;
        Dialect = dialect;
        AllowGlobalReassign = allowGlobalReassign;
    }

    /// <summary>Returns a human-readable bytecode disassembly of this module and its nested functions.</summary>
    public string Disassemble(bool includeNested = true) => Vm.Disassembler.Disassemble(Code, includeNested);
}
