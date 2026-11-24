using System.Buffers.Binary;
using Starlark.Syntax;

namespace Starlark.Eval.Vm;

/// <summary>
/// Compiles a resolved Starlark AST into immutable, thread-safe <see cref="CodeObject"/>s.
/// Uses C# 15 exhaustive switches over <c>closed</c> AST hierarchies and <see cref="VarBinding"/> unions.
/// </summary>
internal sealed class BytecodeCompiler
{
    private readonly CodeMap _codemap;
    private readonly ResolvedScope _scope;
    private readonly List<byte> _code = [];
    private readonly List<StarVal> _constants = [];
    private readonly Dictionary<object, int> _constDedup = [];
    private readonly List<CodeObject> _nested = [];
    private readonly List<(int Slot, string Name, object Decl, DefParams Parms, Stmt? Body, Expr? LambdaBody, ResolvedScope Scope)> _pendingNested = [];
    private readonly List<LineEntry> _lines = [];
    private readonly Stack<LoopContext> _loops = new();
    private Span? _lastSpan;
    private int _stackDepth;
    private int _maxStack;
    private int _iterDepth;
    private int _maxIterators;
    private int _icCount;

    private sealed class LoopContext(int continuePc)
    {
        public int ContinuePc { get; } = continuePc;
        public List<int> BreakPatches { get; } = [];
    }

    private BytecodeCompiler(CodeMap codemap, ResolvedScope scope)
    {
        _codemap = codemap;
        _scope = scope;
    }

    /// <summary>Resolves and compiles a complete Starlark module AST into a <see cref="CodeObject"/>.</summary>
    public static CodeObject CompileModule(AstModule ast, Func<string, bool> isPredeclared, bool allowGlobalReassign)
    {
        var resolved = VmResolver.Resolve(ast, isPredeclared, allowGlobalReassign);
        return CompileRoot("<module>", ast.Statement, ast.Statement, null, ast.CodeMap, resolved);
    }

    /// <summary>Resolves and compiles a single expression AST for <see cref="Interpreter.Eval"/>.</summary>
    public static CodeObject CompileEval(AstModule ast, Expr expr, Func<string, bool> isPredeclared)
    {
        var resolved = VmResolver.Resolve(ast, isPredeclared, allowGlobalReassign: true);
        return CompileRoot("<eval>", expr, null, expr, ast.CodeMap, resolved);
    }

    private static CodeObject CompileRoot(string name, object decl, Stmt? body, Expr? evalExpr, CodeMap codemap, ResolvedScope scope)
    {
        // Compile nested functions iteratively with a queue so 1000-deep nested lambdas/defs never recurse in C#.
        var work = new Queue<(CodeObject[] TargetArray, int TargetSlot, string Name, object Decl, DefParams? Parms, Stmt? Body, Expr? LambdaBody, ResolvedScope Scope)>();
        var root = CompileOne(name, decl, null, body, evalExpr, codemap, scope, work);
        while (work.Count > 0)
        {
            var item = work.Dequeue();
            item.TargetArray[item.TargetSlot] = CompileOne(item.Name, item.Decl, item.Parms, item.Body, item.LambdaBody, codemap, item.Scope, work);
        }
        return root;
    }

    private static CodeObject CompileOne(string name, object decl, DefParams? parms, Stmt? body, Expr? exprBody,
        CodeMap codemap, ResolvedScope scope,
        Queue<(CodeObject[] TargetArray, int TargetSlot, string Name, object Decl, DefParams? Parms, Stmt? Body, Expr? LambdaBody, ResolvedScope Scope)> work)
    {
        var compiler = new BytecodeCompiler(codemap, scope);
        if (exprBody is not null)
        {
            compiler.CompileExpr(exprBody);
            compiler.Emit(Opcode.Return);
        }
        else
        {
            compiler.CompileStmt(body!);
            compiler.Emit(Opcode.None);
            compiler.Emit(Opcode.Return);
        }
        var nestedArr = new CodeObject[compiler._nested.Count];
        foreach (var p in compiler._pendingNested)
        {
            work.Enqueue((nestedArr, p.Slot, p.Name, p.Decl, p.Parms, p.Body, p.LambdaBody, p.Scope));
        }
        var code = compiler.Finish(name, decl, parms, parms?.Params.Count ?? 0, nestedArr);
        BytecodeVerifier.Verify(code);
        return code;
    }

    private CodeObject Finish(string name, object decl, DefParams? parms, int defaultCount, CodeObject[] nestedCodes) => new()
    {
        Name = name,
        Decl = decl,
        CodeMap = _codemap,
        Code = [.. _code],
        Constants = [.. _constants],
        NestedCodes = nestedCodes,
        LocalCount = _scope.LocalCount,
        LocalNames = _scope.LocalNames,
        CellCount = _scope.CellCount,
        CellNames = _scope.CellNames,
        ParamSlots = _scope.ParamSlots,
        ParamIsCell = _scope.ParamIsCell,
        Captures = _scope.Captures,
        FreeNames = _scope.FreeNames,
        GlobalNames = _scope.GlobalNames,
        ReferencedGlobalSlots = _scope.ReferencedGlobalSlots,
        Params = parms,
        DefaultCount = defaultCount,
        MaxStack = Math.Max(_maxStack + 4, 8),
        MaxIterators = _maxIterators,
        IsModule = _scope.IsModule,
        LineTable = [.. _lines],
        AttrCaches = _icCount > 0 ? new AttrIcEntry?[_icCount] : [],
    };

    // ---------------------------------------------------------------- emission helpers

    private void MarkSpan(Span span)
    {
        if (_lastSpan is { } prev && prev == span) return;
        _lastSpan = span;
        int pc = _code.Count;
        if (_lines.Count > 0 && _lines[^1].Pc == pc) _lines[^1] = new LineEntry(pc, span);
        else _lines.Add(new LineEntry(pc, span));
    }

    private void BumpStack(int delta)
    {
        _stackDepth += delta;
        if (_stackDepth > _maxStack) _maxStack = _stackDepth;
        if (_stackDepth < 0) _stackDepth = 0;
    }

    private void Emit(Opcode op)
    {
        _code.Add((byte)op);
    }

    private void Emit(Opcode op, int a)
    {
        _code.Add((byte)op);
        EmitInt(a);
    }

    private void Emit(Opcode op, int a, int b)
    {
        _code.Add((byte)op);
        EmitInt(a);
        EmitInt(b);
    }

    private void EmitInt(int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        _code.Add(buf[0]);
        _code.Add(buf[1]);
        _code.Add(buf[2]);
        _code.Add(buf[3]);
    }

    private int EmitJump(Opcode op)
    {
        _code.Add((byte)op);
        int patchPos = _code.Count;
        EmitInt(0);
        return patchPos;
    }

    private void PatchJump(int patchPos, int targetPc)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, targetPc);
        _code[patchPos] = buf[0];
        _code[patchPos + 1] = buf[1];
        _code[patchPos + 2] = buf[2];
        _code[patchPos + 3] = buf[3];
    }

    private int AddConst(StarVal val)
    {
        if (val.Ref is string or System.Numerics.BigInteger)
        {
            if (_constDedup.TryGetValue(val.Ref, out int existing)) return existing;
            int idx = _constants.Count;
            _constants.Add(val);
            _constDedup[val.Ref] = idx;
            return idx;
        }
        int i = _constants.Count;
        _constants.Add(val);
        return i;
    }

    private int AddConstRef(object obj) => AddConst(StarVal.FromRef(obj));

    private void EmitLoad(Node node)
    {
        var binding = _scope.Bindings[node];
        switch (binding)
        {
            case LocalSlot l:
                Emit(Opcode.LoadLocal, l.Slot);
                break;
            case CellSlot c:
                Emit(Opcode.LoadCell, c.CellIndex);
                break;
            case FreeSlot f:
                Emit(Opcode.LoadFree, f.FreeIndex);
                break;
            case GlobalSlot g:
                Emit(Opcode.LoadGlobal, g.Slot);
                break;
            case UniversalSlot u:
                Emit(Opcode.LoadUniversal, AddConstRef(u.Name));
                break;
        }
        BumpStack(1);
    }

    private void EmitStore(Node node)
    {
        var binding = _scope.Bindings[node];
        switch (binding)
        {
            case LocalSlot l:
                Emit(Opcode.StoreLocal, l.Slot);
                break;
            case CellSlot c:
                Emit(Opcode.StoreCell, c.CellIndex);
                break;
            case GlobalSlot g:
                Emit(Opcode.StoreGlobal, g.Slot);
                break;
            case FreeSlot or UniversalSlot:
                throw new InvalidOperationException("Cannot store into a free or universal variable");
        }
        BumpStack(-1);
    }

    // ---------------------------------------------------------------- statements

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void CompileStmt(Stmt stmt)
    {
        StackGuard.CheckSyntax();
        MarkSpan(stmt.Span);
        switch (stmt)
        {
            case StatementsStmt s:
                foreach (var child in s.Statements) CompileStmt(child);
                return;

            case ExpressionStmt e:
                CompileExpr(e.Expr);
                Emit(Opcode.Pop);
                BumpStack(-1);
                return;

            case AssignStmt a:
                CompileExpr(a.Value);
                if (a.Type is { } annotation)
                {
                    MarkSpan(annotation.Span);
                    CompileExpr(annotation.Expr);
                    MarkSpan(annotation.Span);
                    Emit(Opcode.ToType);
                    MarkSpan(a.Span);
                    Emit(Opcode.CheckAssignType);
                    BumpStack(-1);
                }
                MarkSpan(a.Span);
                CompileAssign(a.Target);
                return;

            case AssignModifyStmt m:
                CompileAssignModify(m);
                return;

            case IfStmt i:
            {
                CompileExpr(i.Condition);
                MarkSpan(i.Span);
                int jumpFalse = EmitJump(Opcode.JumpIfFalse);
                BumpStack(-1);
                CompileStmt(i.Then);
                if (i.Else is not null)
                {
                    int jumpEnd = EmitJump(Opcode.Jump);
                    PatchJump(jumpFalse, _code.Count);
                    CompileStmt(i.Else);
                    PatchJump(jumpEnd, _code.Count);
                }
                else
                {
                    PatchJump(jumpFalse, _code.Count);
                }
                return;
            }

            case ForStmt f:
            {
                EmitIterPush(f.Over, f.Span);
                _iterDepth++;
                if (_iterDepth > _maxIterators) _maxIterators = _iterDepth;

                int loopTop = _code.Count;
                MarkSpan(f.Span);
                int exitPatch = EmitJump(Opcode.IterNext);
                BumpStack(1); // pushed loop item

                var loop = new LoopContext(loopTop);
                _loops.Push(loop);
                CompileAssign(f.Variable);
                CompileStmt(f.Body);
                _loops.Pop();

                Emit(Opcode.Jump, loopTop);
                int loopEnd = _code.Count;
                PatchJump(exitPatch, loopEnd);
                foreach (int bp in loop.BreakPatches) PatchJump(bp, loopEnd);
                _iterDepth--;
                return;
            }

            case DefStmt d:
                CompileMakeFunction(d.Name.Name, d, d.Parameters, d.Body, null, d.ReturnType, d.Span);
                MarkSpan(d.Span);
                EmitStore(d.Name);
                return;

            case ReturnStmt r:
                if (r.Value is null)
                {
                    Emit(Opcode.None);
                    BumpStack(1);
                }
                else
                {
                    CompileExpr(r.Value);
                }
                MarkSpan(r.Span);
                Emit(Opcode.Return);
                BumpStack(-1);
                return;

            case BreakStmt:
            {
                var loop = _loops.Peek();
                Emit(Opcode.IterPop);
                loop.BreakPatches.Add(EmitJump(Opcode.Jump));
                return;
            }

            case ContinueStmt:
                Emit(Opcode.Jump, _loops.Peek().ContinuePc);
                return;

            case PassStmt:
                return;

            case LoadStmt l:
            {
                var bindings = new (string Their, int LocalSlot, bool IsGlobal, bool IsCell)[l.Args.Count];
                for (int i = 0; i < l.Args.Count; i++)
                {
                    var arg = l.Args[i];
                    var b = _scope.Bindings[arg.Local];
                    bindings[i] = b switch
                    {
                        GlobalSlot g => (arg.Their.Value, g.Slot, true, false),
                        LocalSlot loc => (arg.Their.Value, loc.Slot, false, false),
                        CellSlot cell => (arg.Their.Value, cell.CellIndex, false, true),
                        _ => throw new InvalidOperationException("Invalid load binding"),
                    };
                }
                Emit(Opcode.Load, AddConstRef(new LoadSpec(l.Module.Value, bindings)));
                return;
            }
        }
    }

    private void CompileAssign(AssignTarget target)
    {
        StackGuard.CheckSyntax();
        MarkSpan(target.Span);
        switch (target)
        {
            case IdentTarget id:
                EmitStore(id.Ident);
                return;

            case TupleTarget t:
                Emit(Opcode.Unpack, t.Items.Count);
                BumpStack(t.Items.Count - 1);
                foreach (var item in t.Items) CompileAssign(item);
                return;

            case IndexTarget ix:
                CompileExpr(ix.Target);
                CompileExpr(ix.Index);
                MarkSpan(ix.Span);
                Emit(Opcode.Rot3); // [val, target, index] -> [target, index, val]
                Emit(Opcode.SetIndex);
                BumpStack(-3);
                return;

            case DotTarget d:
                CompileExpr(d.Target);
                MarkSpan(d.Span);
                Emit(Opcode.Swap); // [val, owner] -> [owner, val]
                Emit(Opcode.SetAttr, AddConstRef(d.Field.Value));
                BumpStack(-2);
                return;
        }
    }

    private void CompileAssignModify(AssignModifyStmt m)
    {
        switch (m.Target)
        {
            case IdentTarget id:
                // Fast path: `x += small_int_literal` on a plain local slot.
                if (m.Op == AssignOp.Add && m.Value is IntLiteral il
                    && il.Value.Value >= int.MinValue && il.Value.Value <= int.MaxValue
                    && _scope.Bindings[id.Ident] is LocalSlot ls)
                {
                    MarkSpan(m.Span);
                    Emit(Opcode.IncLocal, ls.Slot, (int)il.Value.Value);
                    return;
                }
                MarkSpan(id.Span);
                EmitLoad(id.Ident);
                CompileExpr(m.Value);
                MarkSpan(m.Span);
                Emit(Opcode.InPlaceOp, (int)m.Op);
                BumpStack(-1);
                EmitStore(id.Ident);
                return;

            case IndexTarget ix:
                CompileExpr(ix.Target);
                CompileExpr(ix.Index);
                MarkSpan(ix.Span);
                Emit(Opcode.Dup2);
                BumpStack(2);
                Emit(Opcode.Index);
                BumpStack(-1);
                CompileExpr(m.Value);
                MarkSpan(m.Span);
                Emit(Opcode.InPlaceOp, (int)m.Op);
                BumpStack(-1);
                Emit(Opcode.SetIndex);
                BumpStack(-3);
                return;

            case DotTarget d:
                CompileExpr(d.Target);
                MarkSpan(m.Span);
                Emit(Opcode.None);
                BumpStack(1);
                Emit(Opcode.SetAttr, AddConstRef(d.Field.Value));
                BumpStack(-2);
                return;

            case TupleTarget:
                throw new InvalidOperationException("TupleTarget is rejected by parser for AssignModifyStmt");
        }
    }

    private void CompileMakeFunction(string name, object decl, IReadOnlyList<Parameter> parameters, Stmt? body,
        Expr? lambdaBody, TypeExpr? returnType, Span span)
    {
        var defs = DefParams.Unpack(parameters, _codemap);
        var childScope = _scope.Children[decl];
        int nestedIdx = _nested.Count;
        _nested.Add(null!);
        _pendingNested.Add((nestedIdx, name, decl, defs, body, lambdaBody, childScope));

        // 1. Evaluate defaults in parameter order (pushing Missing.Value where absent).
        foreach (var p in defs.Params)
        {
            if (p.Default is null)
            {
                Emit(Opcode.Const, AddConstRef(Interpreter.Missing.Value));
                BumpStack(1);
            }
            else
            {
                CompileExpr(p.Default);
            }
        }

        // 2. Evaluate parameter type annotations if any exist.
        bool hasParamTypes = defs.Params.Any(p => p.Type is not null);
        if (hasParamTypes)
        {
            foreach (var p in defs.Params)
            {
                if (p.Type is null)
                {
                    Emit(Opcode.None);
                    BumpStack(1);
                }
                else
                {
                    MarkSpan(p.Type.Span);
                    CompileExpr(p.Type.Expr);
                    MarkSpan(p.Type.Span);
                    Emit(Opcode.ToType);
                }
            }
        }

        // 3. Evaluate return type annotation if present.
        bool hasReturnType = returnType is not null;
        if (returnType is not null)
        {
            MarkSpan(returnType.Span);
            CompileExpr(returnType.Expr);
            MarkSpan(returnType.Span);
            Emit(Opcode.ToType);
        }

        int flags = (hasParamTypes ? 1 : 0) | (hasReturnType ? 2 : 0);
        MarkSpan(span);
        Emit(Opcode.MakeFunction, nestedIdx, flags);
        int popped = defs.Params.Count + (hasParamTypes ? defs.Params.Count : 0) + (hasReturnType ? 1 : 0);
        BumpStack(1 - popped);
    }

    // ---------------------------------------------------------------- expressions

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void CompileExpr(Expr expr)
    {
        StackGuard.CheckSyntax();
        MarkSpan(expr.Span);
        switch (expr)
        {
            case IdentExpr id:
                EmitLoad(id);
                return;

            case IntLiteral i:
                if (i.Value.Value >= int.MinValue && i.Value.Value <= int.MaxValue)
                {
                    Emit(Opcode.SmallInt, (int)i.Value.Value);
                }
                else
                {
                    Emit(Opcode.Const, AddConst(StarVal.FromObject(i.Value.Value)));
                }
                BumpStack(1);
                return;

            case FloatLiteral fl:
                Emit(Opcode.Const, AddConst(StarVal.FromFloat(fl.Value)));
                BumpStack(1);
                return;

            case StringLiteral s:
                Emit(Opcode.Const, AddConstRef(s.Value));
                BumpStack(1);
                return;

            case BytesLiteral b:
                Emit(Opcode.Const, AddConstRef(new StarBytes(b.Value)));
                BumpStack(1);
                return;

            case EllipsisLiteral:
                Emit(Opcode.Ellipsis);
                BumpStack(1);
                return;

            case TupleExpr t:
                for (int i = 0; i < t.Items.Count; i++) CompileExpr(t.Items[i]);
                MarkSpan(t.Span);
                Emit(Opcode.MakeTuple, t.Items.Count);
                BumpStack(1 - t.Items.Count);
                return;

            case ListExpr l:
                for (int i = 0; i < l.Items.Count; i++) CompileExpr(l.Items[i]);
                MarkSpan(l.Span);
                Emit(Opcode.MakeList, l.Items.Count);
                BumpStack(1 - l.Items.Count);
                return;

            case DictExpr d:
                CompileDict(d);
                return;

            case NotExpr n:
                CompileExpr(n.Operand);
                MarkSpan(n.Span);
                Emit(Opcode.Not);
                return;

            case MinusExpr m:
                CompileExpr(m.Operand);
                MarkSpan(m.Span);
                Emit(Opcode.Neg);
                return;

            case PlusExpr p:
                CompileExpr(p.Operand);
                MarkSpan(p.Span);
                Emit(Opcode.Plus);
                return;

            case BitNotExpr bn:
                CompileExpr(bn.Operand);
                MarkSpan(bn.Span);
                Emit(Opcode.BitNot);
                return;

            case BinaryExpr bin:
                CompileBinary(bin);
                return;

            case IfExpr ie:
                CompileIfExpr(ie);
                return;

            case DotExpr dot:
                CompileExpr(dot.Target);
                MarkSpan(dot.Span);
                Emit(Opcode.GetAttr, AddConstRef(dot.Field.Value), _icCount++);
                return;

            case IndexExpr ix:
                CompileExpr(ix.Target);
                CompileExpr(ix.Index);
                MarkSpan(ix.Span);
                Emit(Opcode.Index);
                BumpStack(-1);
                return;

            case Index2Expr ix2:
                CompileExpr(ix2.Target);
                CompileExpr(ix2.First);
                CompileExpr(ix2.Second);
                MarkSpan(ix2.Span);
                Emit(Opcode.Index2);
                BumpStack(-2);
                return;

            case SliceExpr sl:
                CompileSlice(sl);
                return;

            case CallExpr call:
                CompileCall(call);
                return;

            case LambdaExpr lam:
                CompileMakeFunction("lambda", lam, lam.Parameters, null, lam.Body, null, lam.Span);
                return;

            case ListComprehension lc:
                CompileListComp(lc);
                return;

            case DictComprehension dc:
                CompileDictComp(dc);
                return;

            case FStringExpr fs:
                for (int i = 0; i < fs.Expressions.Count; i++) CompileExpr(fs.Expressions[i]);
                MarkSpan(fs.Span);
                Emit(Opcode.FormatF, AddConstRef(fs.Format), fs.Expressions.Count);
                BumpStack(1 - fs.Expressions.Count);
                return;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void CompileDict(DictExpr d)
    {
        Emit(Opcode.MakeDict, 0);
        BumpStack(1);
        for (int i = 0; i < d.Entries.Count; i++)
        {
            CompileExpr(d.Entries[i].Key);
            MarkSpan(d.Span);
            Emit(Opcode.DictCheckDup);
            CompileExpr(d.Entries[i].Value);
            MarkSpan(d.Span);
            Emit(Opcode.DictSet, 0);
            BumpStack(-2);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void CompileIfExpr(IfExpr ie)
    {
        CompileExpr(ie.Condition);
        MarkSpan(ie.Span);
        int jumpFalse = EmitJump(Opcode.JumpIfFalse);
        BumpStack(-1);
        CompileExpr(ie.IfTrue);
        int jumpEnd = EmitJump(Opcode.Jump);
        PatchJump(jumpFalse, _code.Count);
        BumpStack(-1);
        CompileExpr(ie.IfFalse);
        PatchJump(jumpEnd, _code.Count);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void CompileSlice(SliceExpr sl)
    {
        CompileExpr(sl.Target);
        EmitOptExpr(sl.Start);
        EmitOptExpr(sl.Stop);
        EmitOptExpr(sl.Step);
        MarkSpan(sl.Span);
        Emit(Opcode.Slice);
        BumpStack(-3);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void CompileListComp(ListComprehension lc)
    {
        Emit(Opcode.MakeList, 0);
        BumpStack(1);
        CompileComprehension(lc, lc.First, lc.Rest, () =>
        {
            CompileExpr(lc.Item);
            MarkSpan(lc.Span);
            Emit(Opcode.ListAppend, 0);
            BumpStack(-1);
        });
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void CompileDictComp(DictComprehension dc)
    {
        Emit(Opcode.MakeDict, 0);
        BumpStack(1);
        CompileComprehension(dc, dc.First, dc.Rest, () =>
        {
            CompileExpr(dc.Key);
            CompileExpr(dc.Value);
            MarkSpan(dc.Span);
            Emit(Opcode.DictSet, 0);
            BumpStack(-2);
        });
    }

    private void EmitOptExpr(Expr? e)
    {
        if (e is null)
        {
            Emit(Opcode.None);
            BumpStack(1);
        }
        else
        {
            CompileExpr(e);
        }
    }

    private void CompileBinary(BinaryExpr bin)
    {
        // Walk left-associative binary chains iteratively so 10,000-term sums never overflow the compiler stack.
        var chain = bin.LeftChain;
        CompileExpr(chain[0].Left);
        foreach (var node in chain)
        {
            if (node.Op is BinOp.And or BinOp.Or)
            {
                MarkSpan(node.Span);
                int shortJump = EmitJump(node.Op == BinOp.And ? Opcode.JumpIfFalseOrPop : Opcode.JumpIfTrueOrPop);
                BumpStack(-1);
                CompileExpr(node.Right);
                PatchJump(shortJump, _code.Count);
            }
            else
            {
                CompileExpr(node.Right);
                MarkSpan(node.Span);
                Emit(BinOpToOpcode(node.Op));
                BumpStack(-1);
            }
        }
    }

    private static Opcode BinOpToOpcode(BinOp op) => op switch
    {
        BinOp.Add => Opcode.Add,
        BinOp.Subtract => Opcode.Sub,
        BinOp.Multiply => Opcode.Mul,
        BinOp.Divide => Opcode.Div,
        BinOp.FloorDivide => Opcode.FloorDiv,
        BinOp.Percent => Opcode.Mod,
        BinOp.LeftShift => Opcode.Shl,
        BinOp.RightShift => Opcode.Shr,
        BinOp.BitAnd => Opcode.BitAnd,
        BinOp.BitOr => Opcode.BitOr,
        BinOp.BitXor => Opcode.BitXor,
        BinOp.Equal => Opcode.Eq,
        BinOp.NotEqual => Opcode.Ne,
        BinOp.Less => Opcode.Lt,
        BinOp.LessOrEqual => Opcode.Le,
        BinOp.Greater => Opcode.Gt,
        BinOp.GreaterOrEqual => Opcode.Ge,
        BinOp.In => Opcode.In,
        BinOp.NotIn => Opcode.NotIn,
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };

    private void CompileComprehension(object compNode, ForClause first, IReadOnlyList<Clause> rest, Action emitBody)
    {
        // Allocate fresh closure cells if any comprehension variable is captured by a nested lambda.
        if (_scope.ComprehensionCellIndices.TryGetValue(compNode, out var cellIndices))
        {
            foreach (int ci in cellIndices) Emit(Opcode.NewCell, ci);
        }

        void CompileFor(ForClause clause, int restIndex)
        {
            EmitIterPush(clause.Over, clause.Over.Span);
            _iterDepth++;
            if (_iterDepth > _maxIterators) _maxIterators = _iterDepth;

            int loopTop = _code.Count;
            int exitPatch = EmitJump(Opcode.IterNext);
            BumpStack(1);
            CompileAssign(clause.Variable);
            CompileClauses(restIndex);
            Emit(Opcode.Jump, loopTop);
            PatchJump(exitPatch, _code.Count);
            _iterDepth--;
        }

        void CompileClauses(int i)
        {
            if (i >= rest.Count)
            {
                emitBody();
                return;
            }
            switch (rest[i])
            {
                case ForClauseClause fc:
                    CompileFor(fc.For, i + 1);
                    return;
                case IfClause ic:
                    CompileExpr(ic.Condition);
                    int skip = EmitJump(Opcode.JumpIfFalse);
                    BumpStack(-1);
                    CompileClauses(i + 1);
                    PatchJump(skip, _code.Count);
                    return;
            }
        }

        CompileFor(first, 0);
    }

    private void EmitIterPush(Expr over, Span span)
    {
        if (over is CallExpr { Function: IdentExpr { Name: "range" } fn, Args: var rargs }
            && rargs.Count is >= 1 and <= 3
            && _scope.Bindings.TryGetValue(fn, out var binding) && binding is UniversalSlot)
        {
            bool allPos = true;
            for (int i = 0; i < rargs.Count; i++)
            {
                if (rargs[i] is not PositionalArgument) { allPos = false; break; }
            }
            if (allPos)
            {
                for (int i = 0; i < rargs.Count; i++) CompileExpr(rargs[i].Value);
                MarkSpan(over.Span);
                Emit(Opcode.ForRangePush, rargs.Count);
                BumpStack(-rargs.Count);
                return;
            }
        }
        CompileExpr(over);
        MarkSpan(span);
        Emit(Opcode.IterPush);
        BumpStack(-1);
    }

    private void CompileCall(CallExpr call)
    {
        bool hasStar = false;
        int posCount = 0;
        bool seenNamed = false;
        foreach (var a in call.Args)
        {
            switch (a)
            {
                case PositionalArgument:
                    if (seenNamed) hasStar = true;
                    else posCount++;
                    break;
                case NamedArgument:
                    seenNamed = true;
                    break;
                case StarArgument or StarStarArgument:
                    hasStar = true;
                    break;
            }
        }

        // Positional method call `obj.method(a0, ...)`: LoadMethod resolves before evaluating args (preserving exact
        // Starlark evaluation order) while avoiding BoundMethod allocations on built-in methods.
        if (!hasStar && !seenNamed && call.Function is DotExpr dot)
        {
            CompileExpr(dot.Target);
            MarkSpan(dot.Span);
            Emit(Opcode.LoadMethod, AddConstRef(dot.Field.Value), _icCount++);
            BumpStack(1); // replaces receiver with [method|sentinel, receiver|attr]
            foreach (var a in call.Args) CompileExpr(a.Value);
            MarkSpan(call.Span);
            Emit(Opcode.CallMethod, posCount);
            BumpStack(-(posCount + 1));
            return;
        }

        CompileExpr(call.Function);
        foreach (var a in call.Args) CompileExpr(a.Value);
        MarkSpan(call.Span);

        if (!hasStar && !seenNamed)
        {
            Emit(Opcode.CallPos, posCount);
        }
        else if (!hasStar)
        {
            var kwNames = new string[call.Args.Count - posCount];
            for (int i = 0; i < kwNames.Length; i++)
            {
                kwNames[i] = ((NamedArgument)call.Args[posCount + i]).Name.Value;
            }
            Emit(Opcode.CallKw, posCount, AddConstRef(kwNames));
        }
        else
        {
            var kinds = new CallArgKind[call.Args.Count];
            var names = new string?[call.Args.Count];
            for (int i = 0; i < call.Args.Count; i++)
            {
                switch (call.Args[i])
                {
                    case PositionalArgument:
                        kinds[i] = CallArgKind.Positional;
                        break;
                    case NamedArgument n:
                        kinds[i] = CallArgKind.Named;
                        names[i] = n.Name.Value;
                        break;
                    case StarArgument:
                        kinds[i] = CallArgKind.Star;
                        break;
                    case StarStarArgument:
                        kinds[i] = CallArgKind.StarStar;
                        break;
                }
            }
            Emit(Opcode.CallStar, AddConstRef(new CallStarSpec(kinds, names)));
        }
        BumpStack(-call.Args.Count);
    }
}

/// <summary>
/// Static bytecode verifier run at compile time. Checks that every instruction decodes in bounds,
/// every jump target lands on a valid instruction boundary, and every slot/constant/nested index is in range.
/// </summary>
internal static class BytecodeVerifier
{
    public static void Verify(CodeObject code)
    {
        var bytes = code.Code;
        var validTargets = new HashSet<int>();
        var jumpTargets = new List<int>();

        int pc = 0;
        while (pc < bytes.Length)
        {
            validTargets.Add(pc);
            var op = (Opcode)bytes[pc++];
            int opCount = OpcodeInfo.OperandCount(op);
            if (pc + opCount * 4 > bytes.Length)
            {
                throw new InvalidOperationException($"Truncated operand for {op} at pc={pc - 1} in `{code.Name}`");
            }
            int a = opCount >= 1 ? BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pc, 4)) : 0;
            int b = opCount >= 2 ? BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pc + 4, 4)) : 0;
            pc += opCount * 4;

            switch (op)
            {
                case Opcode.Const or Opcode.LoadUniversal or Opcode.SetAttr
                    or Opcode.CallStar or Opcode.Load:
                    CheckRange(a, code.Constants.Length, op, code.Name);
                    break;
                case Opcode.GetAttr or Opcode.LoadMethod:
                    CheckRange(a, code.Constants.Length, op, code.Name);
                    CheckRange(b, code.AttrCaches.Length, op, code.Name);
                    break;
                case Opcode.FormatF:
                    CheckRange(a, code.Constants.Length, op, code.Name);
                    break;
                case Opcode.CallKw:
                    CheckRange(b, code.Constants.Length, op, code.Name);
                    break;
                case Opcode.LoadLocal or Opcode.StoreLocal or Opcode.IncLocal:
                    CheckRange(a, code.LocalCount, op, code.Name);
                    break;
                case Opcode.LoadCell or Opcode.StoreCell or Opcode.NewCell:
                    CheckRange(a, code.CellCount, op, code.Name);
                    break;
                case Opcode.LoadFree:
                    CheckRange(a, code.Captures.Length, op, code.Name);
                    break;
                case Opcode.LoadGlobal or Opcode.StoreGlobal:
                    CheckRange(a, code.GlobalNames.Length, op, code.Name);
                    break;
                case Opcode.MakeFunction:
                    CheckRange(a, code.NestedCodes.Length, op, code.Name);
                    break;
                case Opcode.Jump or Opcode.JumpIfFalse or Opcode.JumpIfTrue
                    or Opcode.JumpIfFalseOrPop or Opcode.JumpIfTrueOrPop or Opcode.IterNext:
                    jumpTargets.Add(a);
                    break;
            }
        }

        foreach (int target in jumpTargets)
        {
            if (!validTargets.Contains(target))
            {
                throw new InvalidOperationException($"Invalid jump target {target} in `{code.Name}`");
            }
        }
    }

    private static void CheckRange(int index, int length, Opcode op, string name)
    {
        if ((uint)index >= (uint)length)
        {
            throw new InvalidOperationException($"Operand {index} out of range [0..{length}) for {op} in `{name}`");
        }
    }
}
