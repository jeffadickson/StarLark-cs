using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Starlark.Eval;
using Starlark.Eval.Vm;
using EvalContext = Starlark.Eval.ExecutionContext;

namespace Starlark.Jit;

/// <summary>
/// Optional Tier-2 CIL JIT compiler for hot Starlark leaf functions.
/// Compiles eligible <see cref="CodeObject"/>s to <see cref="DynamicMethod"/> using the exact same
/// 16-byte <see cref="StarVal"/> layout and <see cref="EvalContext"/> step budgets as the bytecode VM,
/// and deoptimizes cleanly back to the bytecode VM on any runtime error or unsupported operation.
/// </summary>
public sealed class StarlarkJit : IVmJitCompiler
{
    private readonly int _hotThreshold;
    private int _compiledCount;

    /// <summary>Creates a Tier-2 CIL JIT compiler that compiles eligible functions after <paramref name="hotThreshold"/> calls.</summary>
    public StarlarkJit(int hotThreshold = 250)
    {
        if (hotThreshold < 1) throw new ArgumentOutOfRangeException(nameof(hotThreshold));
        _hotThreshold = hotThreshold;
    }

    /// <inheritdoc />
    public int HotThreshold => _hotThreshold;

    /// <summary>Number of Starlark functions compiled to CIL by this JIT instance.</summary>
    public int CompiledFunctionCount => Volatile.Read(ref _compiledCount);

    /// <summary>True when this runtime supports dynamic CIL compilation (false under Native AOT and browser WASM).</summary>
    public static bool IsSupported => RuntimeFeature.IsDynamicCodeCompiled;

    /// <summary>
    /// Attaches a Tier-2 CIL JIT to <paramref name="interpreter"/> when <see cref="IsSupported"/> is true.
    /// Safe no-op on Native AOT and WebAssembly where dynamic compilation is unavailable.
    /// </summary>
    public static StarlarkJit? Enable(Interpreter interpreter, int hotThreshold = 250)
    {
        if (!IsSupported) return null;
        var jit = new StarlarkJit(hotThreshold);
        interpreter.JitCompiler = jit;
        return jit;
    }

    // Cached reflection handles for IL emission.
    private static readonly FieldInfo HolderConstantsField = typeof(JitHolder).GetField(nameof(JitHolder.Constants))!;
    private static readonly MethodInfo CtxChargeMethod = typeof(EvalContext).GetMethod(nameof(EvalContext.Charge), [typeof(long)])!;
    private static readonly MethodInfo CtxStepMethod = typeof(EvalContext).GetMethod(nameof(EvalContext.Step), Type.EmptyTypes)!;
    private static readonly FieldInfo StarValNoneField = typeof(StarVal).GetField(nameof(StarVal.None))!;
    private static readonly FieldInfo StarValTrueField = typeof(StarVal).GetField(nameof(StarVal.True))!;
    private static readonly FieldInfo StarValFalseField = typeof(StarVal).GetField(nameof(StarVal.False))!;
    private static readonly MethodInfo StarValFromInt64 = typeof(StarVal).GetMethod(nameof(StarVal.FromInt64), [typeof(long)])!;
    private static readonly MethodInfo StarValFromFloat = typeof(StarVal).GetMethod(nameof(StarVal.FromFloat), [typeof(double)])!;
    private static readonly MethodInfo StarValIsUnassigned = typeof(StarVal).GetProperty(nameof(StarVal.IsUnassigned))!.GetGetMethod()!;
    private static readonly MethodInfo StarValTruthy = typeof(StarVal).GetMethod(nameof(StarVal.Truthy), Type.EmptyTypes)!;

    private static readonly MethodInfo SvAdd = typeof(StarVal).GetMethod(nameof(StarVal.Add))!;
    private static readonly MethodInfo SvSub = typeof(StarVal).GetMethod(nameof(StarVal.Sub))!;
    private static readonly MethodInfo SvMul = typeof(StarVal).GetMethod(nameof(StarVal.Mul))!;
    private static readonly MethodInfo SvDiv = typeof(StarVal).GetMethod(nameof(StarVal.Div))!;
    private static readonly MethodInfo SvFloorDiv = typeof(StarVal).GetMethod(nameof(StarVal.FloorDiv))!;
    private static readonly MethodInfo SvMod = typeof(StarVal).GetMethod(nameof(StarVal.Mod))!;
    private static readonly MethodInfo SvBitAnd = typeof(StarVal).GetMethod(nameof(StarVal.BitAnd))!;
    private static readonly MethodInfo SvBitOr = typeof(StarVal).GetMethod(nameof(StarVal.BitOr))!;
    private static readonly MethodInfo SvBitXor = typeof(StarVal).GetMethod(nameof(StarVal.BitXor))!;
    private static readonly MethodInfo SvShl = typeof(StarVal).GetMethod(nameof(StarVal.Shl))!;
    private static readonly MethodInfo SvShr = typeof(StarVal).GetMethod(nameof(StarVal.Shr))!;
    private static readonly MethodInfo SvNeg = typeof(StarVal).GetMethod(nameof(StarVal.Neg))!;
    private static readonly MethodInfo SvPlus = typeof(StarVal).GetMethod(nameof(StarVal.Plus))!;
    private static readonly MethodInfo SvBitNot = typeof(StarVal).GetMethod(nameof(StarVal.BitNot))!;
    private static readonly MethodInfo SvNot = typeof(StarVal).GetMethod(nameof(StarVal.Not))!;
    private static readonly MethodInfo SvEq = typeof(StarVal).GetMethod(nameof(StarVal.Eq))!;
    private static readonly MethodInfo SvNe = typeof(StarVal).GetMethod(nameof(StarVal.Ne))!;
    private static readonly MethodInfo SvLt = typeof(StarVal).GetMethod(nameof(StarVal.Lt))!;
    private static readonly MethodInfo SvLe = typeof(StarVal).GetMethod(nameof(StarVal.Le))!;
    private static readonly MethodInfo SvGt = typeof(StarVal).GetMethod(nameof(StarVal.Gt))!;
    private static readonly MethodInfo SvGe = typeof(StarVal).GetMethod(nameof(StarVal.Ge))!;

    private static readonly FieldInfo VmCellValueField = typeof(VmCell).GetField(nameof(VmCell.Value))!;

    private sealed class JitHolder(StarVal[] constants)
    {
        public readonly StarVal[] Constants = constants;
    }

    VmJitEntry? IVmJitCompiler.TryCompile(CodeObject code)
    {
        if (!IsSupported) return null;
        if (code.IsModule || code.CellCount > 0 || code.MaxIterators > 0) return null;
        if (code.Params is not { } parms || parms.Indices.Args is not null || parms.Indices.Kwargs is not null) return null;
        if (parms.Params.Count != parms.Indices.NumPositional) return null;

        // Pre-pass: verify every instruction is supported for leaf CIL compilation.
        var bytes = code.Code;
        var instrOffsets = new List<int>();
        int pc = 0;
        while (pc < bytes.Length)
        {
            instrOffsets.Add(pc);
            var op = (Opcode)bytes[pc++];
            if (!IsSupportedOpcode(op)) return null;
            pc += OpcodeInfo.OperandCount(op) * 4;
        }

        // DynamicMethod:
        // bool Invoke(JitHolder holder, EvalContext ctx, StarVal[] stack, int argStart, int argc,
        //             StarVal[] globals, StarVal[]? defaults, VmCell[]? freeVars, out StarVal result)
        var dm = new DynamicMethod(
            $"starlark_jit_{code.Name}",
            typeof(bool),
            [
                typeof(JitHolder), typeof(EvalContext), typeof(StarVal[]), typeof(int), typeof(int),
                typeof(StarVal[]), typeof(StarVal[]), typeof(VmCell[]), typeof(StarVal).MakeByRefType(),
            ],
            typeof(StarlarkJit).Module,
            skipVisibility: true);

        var il = dm.GetILGenerator();

        // Define IL locals for every Starlark local slot, plus return/deopt temporaries.
        var locals = new LocalBuilder[code.LocalCount];
        for (int i = 0; i < code.LocalCount; i++) locals[i] = il.DeclareLocal(typeof(StarVal));
        var tempA = il.DeclareLocal(typeof(StarVal));
        var tempB = il.DeclareLocal(typeof(StarVal));
        var retVal = il.DeclareLocal(typeof(StarVal));
        var okLocal = il.DeclareLocal(typeof(bool));

        var labels = new Dictionary<int, Label>(instrOffsets.Count);
        foreach (int off in instrOffsets) labels[off] = il.DefineLabel();
        var deoptLabel = il.DefineLabel();
        var exitLabel = il.DefineLabel();

        // Count leading required positional parameters (DefParams guarantees all required params precede defaulted ones).
        int requiredCount = 0;
        while (requiredCount < parms.Params.Count && parms.Params[requiredCount].Default is null)
        {
            requiredCount++;
        }

        // If fewer positional args than required were supplied, deoptimize immediately so the VM produces the exact error.
        if (requiredCount > 0)
        {
            il.Emit(OpCodes.Ldarg_S, (byte)4); // argc
            il.Emit(OpCodes.Ldc_I4, requiredCount);
            il.Emit(OpCodes.Blt, deoptLabel);
        }

        // Charge entry step budget (ensures calls to JIT-compiled functions still honor MaxSteps/Timeout/Cancellation).
        il.Emit(OpCodes.Ldarg_1); // ctx
        il.Emit(OpCodes.Ldc_I8, (long)Math.Max(1, instrOffsets.Count));
        il.Emit(OpCodes.Callvirt, CtxChargeMethod);

        // Bind required positional parameters directly from stack[argStart + i].
        for (int i = 0; i < requiredCount; i++)
        {
            int slot = code.ParamSlots[i];
            il.Emit(OpCodes.Ldarg_2); // stack
            il.Emit(OpCodes.Ldarg_3); // argStart
            if (i > 0)
            {
                il.Emit(OpCodes.Ldc_I4, i);
                il.Emit(OpCodes.Add);
            }
            il.Emit(OpCodes.Ldelem, typeof(StarVal));
            il.Emit(OpCodes.Stloc, locals[slot]);
        }

        // Bind optional positional parameters from stack[argStart + i] when supplied, or pre-unboxed defaults[i] otherwise.
        for (int i = requiredCount; i < parms.Params.Count; i++)
        {
            int slot = code.ParamSlots[i];
            var useDefault = il.DefineLabel();
            var bound = il.DefineLabel();
            il.Emit(OpCodes.Ldc_I4, i);
            il.Emit(OpCodes.Ldarg_S, (byte)4); // argc
            il.Emit(OpCodes.Bge_S, useDefault);
            il.Emit(OpCodes.Ldarg_2); // stack
            il.Emit(OpCodes.Ldarg_3); // argStart
            if (i > 0)
            {
                il.Emit(OpCodes.Ldc_I4, i);
                il.Emit(OpCodes.Add);
            }
            il.Emit(OpCodes.Ldelem, typeof(StarVal));
            il.Emit(OpCodes.Stloc, locals[slot]);
            il.Emit(OpCodes.Br_S, bound);

            il.MarkLabel(useDefault);
            il.Emit(OpCodes.Ldarg_S, (byte)6); // defaults
            il.Emit(OpCodes.Ldc_I4, i);
            il.Emit(OpCodes.Ldelem, typeof(StarVal));
            il.Emit(OpCodes.Stloc, tempA);
            il.Emit(OpCodes.Ldloca, tempA);
            il.Emit(OpCodes.Call, StarValIsUnassigned);
            il.Emit(OpCodes.Brtrue, deoptLabel);
            il.Emit(OpCodes.Ldloc, tempA);
            il.Emit(OpCodes.Stloc, locals[slot]);

            il.MarkLabel(bound);
        }

        // Wrap body in try { ... } catch (StarlarkException) { deopt } so runtime errors produce exact VM line-table tracebacks.
        il.BeginExceptionBlock();

        pc = 0;
        while (pc < bytes.Length)
        {
            int instrPc = pc;
            il.MarkLabel(labels[instrPc]);
            var op = (Opcode)bytes[pc++];

            switch (op)
            {
                case Opcode.Nop:
                    break;

                case Opcode.None:
                    il.Emit(OpCodes.Ldsfld, StarValNoneField);
                    break;

                case Opcode.True:
                    il.Emit(OpCodes.Ldsfld, StarValTrueField);
                    break;

                case Opcode.False:
                    il.Emit(OpCodes.Ldsfld, StarValFalseField);
                    break;

                case Opcode.SmallInt:
                {
                    int n = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pc, 4));
                    pc += 4;
                    il.Emit(OpCodes.Ldc_I8, (long)n);
                    il.Emit(OpCodes.Call, StarValFromInt64);
                    break;
                }

                case Opcode.Const:
                {
                    int k = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pc, 4));
                    pc += 4;
                    var cv = code.Constants[k];
                    if (cv.IsInt64)
                    {
                        il.Emit(OpCodes.Ldc_I8, cv.Bits);
                        il.Emit(OpCodes.Call, StarValFromInt64);
                    }
                    else if (cv.IsFloat)
                    {
                        il.Emit(OpCodes.Ldc_R8, cv.AsFloat());
                        il.Emit(OpCodes.Call, StarValFromFloat);
                    }
                    else if (cv.IsNone)
                    {
                        il.Emit(OpCodes.Ldsfld, StarValNoneField);
                    }
                    else if (cv.IsBool)
                    {
                        il.Emit(OpCodes.Ldsfld, cv.Bits != 0 ? StarValTrueField : StarValFalseField);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, HolderConstantsField);
                        il.Emit(OpCodes.Ldc_I4, k);
                        il.Emit(OpCodes.Ldelem, typeof(StarVal));
                    }
                    break;
                }

                case Opcode.LoadLocal:
                {
                    int s = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pc, 4));
                    pc += 4;
                    var assigned = il.DefineLabel();
                    il.Emit(OpCodes.Ldloca, locals[s]);
                    il.Emit(OpCodes.Call, StarValIsUnassigned);
                    il.Emit(OpCodes.Brfalse_S, assigned);
                    il.Emit(OpCodes.Leave, deoptLabel);
                    il.MarkLabel(assigned);
                    il.Emit(OpCodes.Ldloc, locals[s]);
                    break;
                }

                case Opcode.StoreLocal:
                {
                    int s = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pc, 4));
                    pc += 4;
                    il.Emit(OpCodes.Stloc, locals[s]);
                    break;
                }

                case Opcode.IncLocal:
                {
                    int s = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pc, 4));
                    int delta = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pc + 4, 4));
                    pc += 8;
                    var assigned = il.DefineLabel();
                    il.Emit(OpCodes.Ldloca, locals[s]);
                    il.Emit(OpCodes.Call, StarValIsUnassigned);
                    il.Emit(OpCodes.Brfalse_S, assigned);
                    il.Emit(OpCodes.Leave, deoptLabel);
                    il.MarkLabel(assigned);
                    il.Emit(OpCodes.Ldloc, locals[s]);
                    il.Emit(OpCodes.Ldc_I8, (long)delta);
                    il.Emit(OpCodes.Call, StarValFromInt64);
                    il.Emit(OpCodes.Call, SvAdd);
                    il.Emit(OpCodes.Stloc, locals[s]);
                    break;
                }

                case Opcode.LoadGlobal:
                {
                    int g = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pc, 4));
                    pc += 4;
                    var assigned = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_S, (byte)5); // globals
                    il.Emit(OpCodes.Ldc_I4, g);
                    il.Emit(OpCodes.Ldelem, typeof(StarVal));
                    il.Emit(OpCodes.Stloc, tempA);
                    il.Emit(OpCodes.Ldloca, tempA);
                    il.Emit(OpCodes.Call, StarValIsUnassigned);
                    il.Emit(OpCodes.Brfalse_S, assigned);
                    il.Emit(OpCodes.Leave, deoptLabel);
                    il.MarkLabel(assigned);
                    il.Emit(OpCodes.Ldloc, tempA);
                    break;
                }

                case Opcode.LoadFree:
                {
                    int f = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pc, 4));
                    pc += 4;
                    var assigned = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_S, (byte)7); // freeVars
                    il.Emit(OpCodes.Ldc_I4, f);
                    il.Emit(OpCodes.Ldelem_Ref);
                    il.Emit(OpCodes.Ldfld, VmCellValueField);
                    il.Emit(OpCodes.Stloc, tempA);
                    il.Emit(OpCodes.Ldloca, tempA);
                    il.Emit(OpCodes.Call, StarValIsUnassigned);
                    il.Emit(OpCodes.Brfalse_S, assigned);
                    il.Emit(OpCodes.Leave, deoptLabel);
                    il.MarkLabel(assigned);
                    il.Emit(OpCodes.Ldloc, tempA);
                    break;
                }

                case Opcode.Pop:
                    il.Emit(OpCodes.Pop);
                    break;

                case Opcode.Dup:
                    il.Emit(OpCodes.Dup);
                    break;

                case Opcode.Swap:
                    il.Emit(OpCodes.Stloc, tempB);
                    il.Emit(OpCodes.Stloc, tempA);
                    il.Emit(OpCodes.Ldloc, tempB);
                    il.Emit(OpCodes.Ldloc, tempA);
                    break;

                case Opcode.Add: il.Emit(OpCodes.Call, SvAdd); break;
                case Opcode.Sub: il.Emit(OpCodes.Call, SvSub); break;
                case Opcode.Mul: il.Emit(OpCodes.Call, SvMul); break;
                case Opcode.Div: il.Emit(OpCodes.Call, SvDiv); break;
                case Opcode.FloorDiv: il.Emit(OpCodes.Call, SvFloorDiv); break;
                case Opcode.Mod: il.Emit(OpCodes.Call, SvMod); break;
                case Opcode.BitAnd: il.Emit(OpCodes.Call, SvBitAnd); break;
                case Opcode.BitOr: il.Emit(OpCodes.Call, SvBitOr); break;
                case Opcode.BitXor: il.Emit(OpCodes.Call, SvBitXor); break;
                case Opcode.Shl: il.Emit(OpCodes.Call, SvShl); break;
                case Opcode.Shr: il.Emit(OpCodes.Call, SvShr); break;
                case Opcode.Neg: il.Emit(OpCodes.Call, SvNeg); break;
                case Opcode.Plus: il.Emit(OpCodes.Call, SvPlus); break;
                case Opcode.BitNot: il.Emit(OpCodes.Call, SvBitNot); break;
                case Opcode.Not: il.Emit(OpCodes.Call, SvNot); break;
                case Opcode.Eq: il.Emit(OpCodes.Call, SvEq); break;
                case Opcode.Ne: il.Emit(OpCodes.Call, SvNe); break;
                case Opcode.Lt: il.Emit(OpCodes.Call, SvLt); break;
                case Opcode.Le: il.Emit(OpCodes.Call, SvLe); break;
                case Opcode.Gt: il.Emit(OpCodes.Call, SvGt); break;
                case Opcode.Ge: il.Emit(OpCodes.Call, SvGe); break;

                case Opcode.Jump:
                {
                    int target = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pc, 4));
                    pc += 4;
                    if (target <= instrPc)
                    {
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Callvirt, CtxStepMethod);
                    }
                    il.Emit(OpCodes.Br, labels[target]);
                    break;
                }

                case Opcode.JumpIfFalse:
                {
                    int target = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pc, 4));
                    pc += 4;
                    il.Emit(OpCodes.Stloc, tempA);
                    il.Emit(OpCodes.Ldloca, tempA);
                    il.Emit(OpCodes.Call, StarValTruthy);
                    il.Emit(OpCodes.Brfalse, labels[target]);
                    break;
                }

                case Opcode.JumpIfTrue:
                {
                    int target = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pc, 4));
                    pc += 4;
                    il.Emit(OpCodes.Stloc, tempA);
                    il.Emit(OpCodes.Ldloca, tempA);
                    il.Emit(OpCodes.Call, StarValTruthy);
                    il.Emit(OpCodes.Brtrue, labels[target]);
                    break;
                }

                case Opcode.JumpIfFalseOrPop:
                {
                    int target = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pc, 4));
                    pc += 4;
                    var popLabel = il.DefineLabel();
                    il.Emit(OpCodes.Stloc, tempA);
                    il.Emit(OpCodes.Ldloca, tempA);
                    il.Emit(OpCodes.Call, StarValTruthy);
                    il.Emit(OpCodes.Brtrue, popLabel);
                    il.Emit(OpCodes.Ldloc, tempA);
                    il.Emit(OpCodes.Br, labels[target]);
                    il.MarkLabel(popLabel);
                    break;
                }

                case Opcode.JumpIfTrueOrPop:
                {
                    int target = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pc, 4));
                    pc += 4;
                    var popLabel = il.DefineLabel();
                    il.Emit(OpCodes.Stloc, tempA);
                    il.Emit(OpCodes.Ldloca, tempA);
                    il.Emit(OpCodes.Call, StarValTruthy);
                    il.Emit(OpCodes.Brfalse, popLabel);
                    il.Emit(OpCodes.Ldloc, tempA);
                    il.Emit(OpCodes.Br, labels[target]);
                    il.MarkLabel(popLabel);
                    break;
                }

                case Opcode.Return:
                {
                    il.Emit(OpCodes.Stloc, retVal);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Stloc, okLocal);
                    il.Emit(OpCodes.Leave, exitLabel);
                    break;
                }
            }
        }

        il.BeginCatchBlock(typeof(StarlarkException));
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Leave, deoptLabel);
        il.EndExceptionBlock();

        il.MarkLabel(deoptLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, okLocal);

        il.MarkLabel(exitLabel);
        il.Emit(OpCodes.Ldarg_S, (byte)8); // out StarVal result
        il.Emit(OpCodes.Ldloc, retVal);
        il.Emit(OpCodes.Stobj, typeof(StarVal));
        il.Emit(OpCodes.Ldloc, okLocal);
        il.Emit(OpCodes.Ret);

        var holder = new JitHolder(code.Constants);
        var entry = dm.CreateDelegate<VmJitEntry>(holder);
        Interlocked.Increment(ref _compiledCount);
        return entry;
    }

    private static bool IsSupportedOpcode(Opcode op) => op switch
    {
        Opcode.Nop or Opcode.None or Opcode.True or Opcode.False or Opcode.SmallInt or Opcode.Const
            or Opcode.LoadLocal or Opcode.StoreLocal or Opcode.IncLocal or Opcode.LoadGlobal or Opcode.LoadFree
            or Opcode.Pop or Opcode.Dup or Opcode.Swap
            or Opcode.Add or Opcode.Sub or Opcode.Mul or Opcode.Div or Opcode.FloorDiv or Opcode.Mod
            or Opcode.BitAnd or Opcode.BitOr or Opcode.BitXor or Opcode.Shl or Opcode.Shr
            or Opcode.Neg or Opcode.Plus or Opcode.BitNot or Opcode.Not
            or Opcode.Eq or Opcode.Ne or Opcode.Lt or Opcode.Le or Opcode.Gt or Opcode.Ge
            or Opcode.Jump or Opcode.JumpIfFalse or Opcode.JumpIfTrue
            or Opcode.JumpIfFalseOrPop or Opcode.JumpIfTrueOrPop
            or Opcode.Return => true,
        _ => false,
    };
}
