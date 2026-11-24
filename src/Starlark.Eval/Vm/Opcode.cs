namespace Starlark.Eval.Vm;

/// <summary>
/// Compact bytecode opcodes for the Starlark VM. Operands follow the opcode byte as little-endian <see cref="int"/>s
/// (or a single <see cref="byte"/> where noted).
/// </summary>
internal enum Opcode : byte
{
    Nop = 0,

    // Constants & literals
    Const,              // int constIdx
    None,
    True,
    False,
    Ellipsis,
    SmallInt,           // int value

    // Variables (static slots assigned by VmResolver)
    LoadLocal,          // int slot
    StoreLocal,         // int slot
    LoadCell,           // int cellIdx
    StoreCell,          // int cellIdx
    NewCell,            // int cellIdx (allocates a fresh VmCell for comprehension scopes inside loops)
    LoadFree,           // int freeIdx
    LoadGlobal,         // int globalSlot
    StoreGlobal,        // int globalSlot
    LoadUniversal,      // int constIdx (string name)

    // Stack manipulation
    Pop,
    Dup,
    Dup2,
    Swap,
    Rot3,

    // Unary & binary operators
    Add,
    Sub,
    Mul,
    Div,
    FloorDiv,
    Mod,
    Shl,
    Shr,
    BitAnd,
    BitOr,
    BitXor,
    Neg,
    Plus,
    BitNot,
    Not,
    Eq,
    Ne,
    Lt,
    Le,
    Gt,
    Ge,
    In,
    NotIn,

    // In-place augmented assignment (+=, |=, &=, -=, ^= on mutable containers, else binary op)
    InPlaceOp,          // int (AssignOp)

    // Specialized local fast path
    IncLocal,           // int slot, int delta

    // Control flow (absolute bytecode offsets)
    Jump,               // int targetPc
    JumpIfFalse,        // int targetPc (pops condition)
    JumpIfTrue,         // int targetPc (pops condition)
    JumpIfFalseOrPop,   // int targetPc (peeks; jumps keeping value if false, else pops)
    JumpIfTrueOrPop,    // int targetPc (peeks; jumps keeping value if true, else pops)

    // Iteration (per-frame iterator stack, locks non-frozen mutables)
    IterPush,
    ForRangePush,       // int argc (1..3 int64 range args -> Int64Range VmIterator without allocating StarRange)
    IterNext,           // int endTargetPc (pushes next item or pops iterator and jumps)
    IterPop,

    // Containers, indexing, attributes, unpacking
    MakeList,           // int count
    MakeTuple,          // int count
    MakeDict,           // int pairCount (checks duplicate keys in insertion order)
    DictCheckDup,       // peeks dict (sp-2) and key (sp-1); throws if duplicate key
    ListAppend,         // int stackDepth (appends top to StarList below stackDepth items)
    DictSet,            // int stackDepth (sets key, value into StarDict below stackDepth items)
    Index,
    Index2,
    SetIndex,           // pops value, index, target (target[index] = value)
    Slice,              // pops step, stop, start, target
    GetAttr,            // int nameConstIdx, int icSlot
    SetAttr,            // int nameConstIdx (pops value, target; raises exact field-assign error)
    Unpack,             // int count (pushes items in reverse so top is item 0)
    FormatF,            // int formatConstIdx, int exprCount

    // Runtime type annotations
    ToType,             // converts top StarVal via TypeEval.ToTy
    CheckAssignType,    // pops Ty, peeks value, throws exact assignment annotation error on mismatch

    // Functions & calls
    MakeFunction,       // int nestedCodeIdx, int flags (bit 0 = hasParamTypes, bit 1 = hasReturnType)
    CallPos,            // int argc (stack: callee, arg0..argN-1)
    LoadMethod,         // int nameConstIdx, int icSlot (replaces receiver with [method|sentinel, receiver|attr])
    CallMethod,         // int argc (stack: method|sentinel, receiver|attr, arg0..argN-1)
    CallKw,             // int posCount, int kwNamesConstIdx (string[])
    CallStar,           // int callSpecConstIdx (CallArgKind[] + string?[] names)
    Return,

    // Module loading (pushes a module-load frame onto the VM heap stack; zero C# recursion)
    Load,               // int loadSpecConstIdx (LoadSpec)
}

/// <summary>Argument shape for <see cref="Opcode.CallStar"/>.</summary>
internal enum CallArgKind : byte
{
    Positional,
    Named,
    Star,
    StarStar,
}

/// <summary>Compiled metadata for a call with <c>*args</c> and/or <c>**kwargs</c>.</summary>
internal sealed record CallStarSpec(CallArgKind[] Kinds, string?[] Names);

/// <summary>Compiled metadata for a <c>load()</c> statement.</summary>
internal sealed record LoadSpec(string ModuleId, (string Their, int LocalSlot, bool IsGlobal, bool IsCell)[] Bindings);

/// <summary>Metadata about each opcode's operand layout, used by the disassembler and verifier.</summary>
internal static class OpcodeInfo
{
    /// <summary>Number of 4-byte integer operands following <paramref name="op"/>.</summary>
    public static int OperandCount(Opcode op) => op switch
    {
        Opcode.Const or Opcode.SmallInt or Opcode.LoadLocal or Opcode.StoreLocal
            or Opcode.LoadCell or Opcode.StoreCell or Opcode.NewCell or Opcode.LoadFree
            or Opcode.LoadGlobal or Opcode.StoreGlobal or Opcode.LoadUniversal
            or Opcode.InPlaceOp
            or Opcode.Jump or Opcode.JumpIfFalse or Opcode.JumpIfTrue
            or Opcode.JumpIfFalseOrPop or Opcode.JumpIfTrueOrPop
            or Opcode.ForRangePush or Opcode.IterNext
            or Opcode.MakeList or Opcode.MakeTuple or Opcode.MakeDict
            or Opcode.ListAppend or Opcode.DictSet
            or Opcode.SetAttr or Opcode.Unpack
            or Opcode.CallPos or Opcode.CallMethod or Opcode.CallStar or Opcode.Load => 1,

        Opcode.IncLocal or Opcode.GetAttr or Opcode.LoadMethod or Opcode.FormatF or Opcode.MakeFunction or Opcode.CallKw => 2,

        _ => 0,
    };
}
