using Starlark.Syntax;

namespace Starlark.Eval.Vm;

/// <summary>Slot binding in the current function/module frame (non-captured local).</summary>
internal sealed record LocalSlot(int Slot, string Name);

/// <summary>Cell binding in the current frame (a local captured by an inner closure).</summary>
internal sealed record CellSlot(int CellIndex, string Name);

/// <summary>Free variable read from an enclosing non-module frame's cell.</summary>
internal sealed record FreeSlot(int FreeIndex, string Name);

/// <summary>Module-level global variable slot.</summary>
internal sealed record GlobalSlot(int Slot, string Name);

/// <summary>Predeclared universal name (builtin or host-defined global).</summary>
internal sealed record UniversalSlot(string Name);

/// <summary>
/// C# 15 discriminated union describing how an identifier or binding target was statically resolved.
/// Exhaustively matched in <see cref="BytecodeCompiler"/>.
/// </summary>
internal union VarBinding(LocalSlot, CellSlot, FreeSlot, GlobalSlot, UniversalSlot);

/// <summary>Resolved scope metadata for one compiled unit (module, def, or lambda).</summary>
internal sealed class ResolvedScope
{
    public required bool IsModule { get; init; }
    public required int LocalCount { get; init; }
    public required string[] LocalNames { get; init; }
    public required int CellCount { get; init; }
    public required string[] CellNames { get; init; }
    public required CaptureSource[] Captures { get; init; }
    public required string[] FreeNames { get; init; }
    public required int[] ParamSlots { get; init; }
    public required bool[] ParamIsCell { get; init; }
    public required int[] ReferencedGlobalSlots { get; init; }
    public required Dictionary<Node, VarBinding> Bindings { get; init; }
    public required Dictionary<object, int[]> ComprehensionCellIndices { get; init; }
    public required Dictionary<object, ResolvedScope> Children { get; init; }
    public required string[] GlobalNames { get; init; }
}

/// <summary>
/// Static scope and slot resolver for the bytecode VM. Assigns slot numbers for locals, closure cells,
/// free variables (including transitive captures), module globals, and comprehension-local slots, and
/// records <see cref="CodeObject.ReferencedGlobalSlots"/> for futures snapshotting.
/// </summary>
internal sealed class VmResolver
{
    private sealed class UnitBuilder(UnitBuilder? parent, bool isModule)
    {
        public UnitBuilder? Parent { get; } = parent;
        public bool IsModule { get; } = isModule;
        public Dictionary<string, int> NameToLocal { get; } = [];
        public List<string> LocalNames { get; } = [];
        public HashSet<string> CapturedNames { get; } = [];
        public Dictionary<string, int> NameToCell { get; } = [];
        public List<string> CellNames { get; } = [];
        public Dictionary<string, int> NameToFree { get; } = [];
        public List<CaptureSource> Captures { get; } = [];
        public List<string> FreeNames { get; } = [];
        public HashSet<int> ReferencedGlobals { get; } = [];
        public Dictionary<Node, VarBinding> Bindings { get; } = [with(ReferenceEqualityComparer.Instance)];
        public Dictionary<object, List<string>> CompVarKeys { get; } = [with(ReferenceEqualityComparer.Instance)];
        public Dictionary<object, ResolvedScope> Children { get; } = [with(ReferenceEqualityComparer.Instance)];

        // Pending references inside this unit whose target slot/cell is finalized after capture analysis.
        public List<(Node Node, string Key, bool IsWrite, LexScope LexScope)> PendingRefs { get; } = [];
        public List<(object CompNode, List<string> UniqueKeys)> PendingComps { get; } = [];
        public List<string> ParamNames { get; } = [];

        public string DeclareUniqueLocal(string displayName, string uniqueKey)
        {
            if (!NameToLocal.ContainsKey(uniqueKey))
            {
                NameToLocal[uniqueKey] = LocalNames.Count;
                LocalNames.Add(displayName);
            }
            return uniqueKey;
        }
    }

    private sealed class LexScope(LexScope? parent, UnitBuilder unit, bool isModule)
    {
        public LexScope? Parent { get; } = parent;
        public UnitBuilder Unit { get; } = unit;
        public bool IsModule { get; } = isModule;

        // Maps Starlark identifier name -> unique local key inside Unit (equals name for def/module, mangled for comprehensions).
        public Dictionary<string, string> Vars { get; } = [];
    }

    private readonly Dictionary<string, int> _globalSlots = [];
    private readonly List<string> _globalNames = [];
    private string[] _sharedGlobalNames = [];
    private int _compCounter;

    /// <summary>
    /// Runs standard static validation via <see cref="Resolver.Resolve"/> and then computes slot assignments
    /// for the entire AST.
    /// </summary>
    public static ResolvedScope Resolve(AstModule ast, Func<string, bool> isPredeclared, bool allowGlobalReassign)
    {
        // Reuse the existing Resolver so every static error message and source span matches the tree walker exactly.
        var moduleNames = Resolver.Resolve(ast, isPredeclared, allowGlobalReassign);
        var vr = new VmResolver();
        foreach (var name in moduleNames) vr.EnsureGlobal(name);
        vr._sharedGlobalNames = [.. vr._globalNames];
        return vr.BuildModule(ast.Statement);
    }

    private int EnsureGlobal(string name)
    {
        if (!_globalSlots.TryGetValue(name, out int slot))
        {
            slot = _globalNames.Count;
            _globalSlots[name] = slot;
            _globalNames.Add(name);
        }
        return slot;
    }

    private ResolvedScope BuildModule(Stmt root)
    {
        var unit = new UnitBuilder(null, isModule: true);
        var lex = new LexScope(null, unit, isModule: true);
        foreach (var name in _globalNames) lex.Vars[name] = name;

        WalkStmt(root, lex);
        return FinalizeUnit(unit);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void WalkStmt(Stmt stmt, LexScope scope)
    {
        StackGuard.CheckSyntax();
        switch (stmt)
        {
            case StatementsStmt s:
                foreach (var child in s.Statements) WalkStmt(child, scope);
                return;
            case ExpressionStmt e:
                WalkExpr(e.Expr, scope);
                return;
            case AssignStmt a:
                WalkExpr(a.Value, scope);
                if (a.Type is not null) WalkExpr(a.Type.Expr, scope);
                WalkTarget(a.Target, scope);
                return;
            case AssignModifyStmt m:
                if (m.Target is IdentTarget it) RecordRef(it.Ident, it.Ident.Name, isWrite: true, scope);
                else WalkTarget(m.Target, scope);
                WalkExpr(m.Value, scope);
                return;
            case IfStmt i:
                WalkExpr(i.Condition, scope);
                WalkStmt(i.Then, scope);
                if (i.Else is not null) WalkStmt(i.Else, scope);
                return;
            case ForStmt f:
                WalkExpr(f.Over, scope);
                WalkTarget(f.Variable, scope);
                WalkStmt(f.Body, scope);
                return;
            case DefStmt d:
                WalkDef(d, scope);
                return;
            case ReturnStmt r:
                if (r.Value is not null) WalkExpr(r.Value, scope);
                return;
            case BreakStmt or ContinueStmt or PassStmt:
                return;
            case LoadStmt l:
                foreach (var arg in l.Args) RecordRef(arg.Local, arg.Local.Name, isWrite: true, scope);
                return;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void WalkDef(DefStmt d, LexScope scope)
    {
        // Defaults and annotations are evaluated in the enclosing scope.
        foreach (var p in d.Parameters)
        {
            if (p.Type is not null) WalkExpr(p.Type.Expr, scope);
            if (p.Default is not null) WalkExpr(p.Default, scope);
        }
        if (d.ReturnType is not null) WalkExpr(d.ReturnType.Expr, scope);
        RecordRef(d.Name, d.Name.Name, isWrite: true, scope);
        var childScope = BuildFunction(d, d.Parameters, d.Body, null, scope);
        scope.Unit.Children[d] = childScope;
        foreach (int g in childScope.ReferencedGlobalSlots) scope.Unit.ReferencedGlobals.Add(g);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private ResolvedScope BuildFunction(object decl, IReadOnlyList<Parameter> parameters, Stmt? body, Expr? lambdaBody, LexScope outer)
    {
        var unit = new UnitBuilder(outer.Unit, isModule: false);
        var fnScope = new LexScope(outer, unit, isModule: false);

        var unpacked = DefParams.Unpack(parameters, new CodeMap("", ""));
        foreach (var p in unpacked.Params)
        {
            string name = p.Ident.Name;
            unit.ParamNames.Add(name);
            unit.DeclareUniqueLocal(name, name);
            fnScope.Vars[name] = name;
        }
        if (body is not null)
        {
            var localSet = new HashSet<string>();
            LocalCollector.Collect(body, localSet);
            foreach (var name in localSet)
            {
                unit.DeclareUniqueLocal(name, name);
                fnScope.Vars[name] = name;
            }
            WalkStmt(body, fnScope);
        }
        else if (lambdaBody is not null)
        {
            WalkExpr(lambdaBody, fnScope);
        }

        return FinalizeUnit(unit);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void WalkTarget(AssignTarget target, LexScope scope)
    {
        StackGuard.CheckSyntax();
        switch (target)
        {
            case IdentTarget id:
                RecordRef(id.Ident, id.Ident.Name, isWrite: true, scope);
                return;
            case TupleTarget t:
                foreach (var item in t.Items) WalkTarget(item, scope);
                return;
            case IndexTarget ix:
                WalkExpr(ix.Target, scope);
                WalkExpr(ix.Index, scope);
                return;
            case DotTarget d:
                WalkExpr(d.Target, scope);
                return;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void WalkExpr(Expr expr, LexScope scope)
    {
        StackGuard.CheckSyntax();
        switch (expr)
        {
            case BinaryExpr bin:
                WalkBinary(bin, scope);
                return;
            case IdentExpr id:
                RecordRef(id, id.Name, isWrite: false, scope);
                return;
            case LambdaExpr lam:
                WalkLambda(lam, scope);
                return;
            case ListComprehension lc:
                WalkListComp(lc, scope);
                return;
            case DictComprehension dc:
                WalkDictComp(dc, scope);
                return;
            case TupleExpr t:
                for (int i = 0; i < t.Items.Count; i++) WalkExpr(t.Items[i], scope);
                return;
            case ListExpr l:
                for (int i = 0; i < l.Items.Count; i++) WalkExpr(l.Items[i], scope);
                return;
            case DictExpr d:
                for (int i = 0; i < d.Entries.Count; i++) { WalkExpr(d.Entries[i].Key, scope); WalkExpr(d.Entries[i].Value, scope); }
                return;
            case DotExpr dot:
                WalkExpr(dot.Target, scope);
                return;
            case CallExpr call:
                WalkExpr(call.Function, scope);
                for (int i = 0; i < call.Args.Count; i++) WalkExpr(call.Args[i].Value, scope);
                return;
            case IndexExpr ix:
                WalkExpr(ix.Target, scope);
                WalkExpr(ix.Index, scope);
                return;
            case Index2Expr ix2:
                WalkExpr(ix2.Target, scope);
                WalkExpr(ix2.First, scope);
                WalkExpr(ix2.Second, scope);
                return;
            case SliceExpr sl:
                WalkExpr(sl.Target, scope);
                if (sl.Start is not null) WalkExpr(sl.Start, scope);
                if (sl.Stop is not null) WalkExpr(sl.Stop, scope);
                if (sl.Step is not null) WalkExpr(sl.Step, scope);
                return;
            case IfExpr ie:
                WalkExpr(ie.Condition, scope);
                WalkExpr(ie.IfTrue, scope);
                WalkExpr(ie.IfFalse, scope);
                return;
            case NotExpr n:
                WalkExpr(n.Operand, scope);
                return;
            case MinusExpr m:
                WalkExpr(m.Operand, scope);
                return;
            case PlusExpr p:
                WalkExpr(p.Operand, scope);
                return;
            case BitNotExpr bn:
                WalkExpr(bn.Operand, scope);
                return;
            case FStringExpr fs:
                for (int i = 0; i < fs.Expressions.Count; i++) WalkExpr(fs.Expressions[i], scope);
                return;
            case IntLiteral or FloatLiteral or StringLiteral or BytesLiteral or EllipsisLiteral:
                return;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void WalkBinary(BinaryExpr bin, LexScope scope)
    {
        var chain = bin.LeftChain;
        WalkExpr(chain[0].Left, scope);
        foreach (var node in chain) WalkExpr(node.Right, scope);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void WalkLambda(LambdaExpr lam, LexScope scope)
    {
        foreach (var p in lam.Parameters)
        {
            if (p.Type is not null) WalkExpr(p.Type.Expr, scope);
            if (p.Default is not null) WalkExpr(p.Default, scope);
        }
        var childScope = BuildFunction(lam, lam.Parameters, null, lam.Body, scope);
        scope.Unit.Children[lam] = childScope;
        foreach (int g in childScope.ReferencedGlobalSlots) scope.Unit.ReferencedGlobals.Add(g);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void WalkListComp(ListComprehension lc, LexScope scope) =>
        WalkComprehension(lc, lc.First, lc.Rest, scope, comp => WalkExpr(lc.Item, comp));

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void WalkDictComp(DictComprehension dc, LexScope scope) =>
        WalkComprehension(dc, dc.First, dc.Rest, scope, comp => { WalkExpr(dc.Key, comp); WalkExpr(dc.Value, comp); });

    private void WalkComprehension(object compNode, ForClause first, IReadOnlyList<Clause> rest, LexScope outer, Action<LexScope> walkBody)
    {
        // The first iterable is evaluated in the enclosing scope.
        WalkExpr(first.Over, outer);

        int id = _compCounter++;
        var comp = new LexScope(outer, outer.Unit, isModule: false);
        var uniqueKeys = new List<string>();
        void BindCompVar(AssignIdent ident)
        {
            if (!comp.Vars.ContainsKey(ident.Name))
            {
                string key = $"$c{id}_{ident.Name}";
                outer.Unit.DeclareUniqueLocal(ident.Name, key);
                comp.Vars[ident.Name] = key;
                uniqueKeys.Add(key);
            }
        }
        first.Variable.VisitLvalue(BindCompVar);
        foreach (var c in rest)
        {
            if (c is ForClauseClause fc) fc.For.Variable.VisitLvalue(BindCompVar);
        }
        outer.Unit.PendingComps.Add((compNode, uniqueKeys));

        WalkTarget(first.Variable, comp);
        foreach (var c in rest)
        {
            switch (c)
            {
                case ForClauseClause fc:
                    WalkExpr(fc.For.Over, comp);
                    WalkTarget(fc.For.Variable, comp);
                    break;
                case IfClause ic:
                    WalkExpr(ic.Condition, comp);
                    break;
            }
        }
        walkBody(comp);
    }

    private void RecordRef(Node node, string name, bool isWrite, LexScope scope)
    {
        // Locate the lexical scope that owns `name`.
        LexScope? owner = null;
        string? ownerKey = null;
        for (var s = scope; s is not null; s = s.Parent)
        {
            if (s.Vars.TryGetValue(name, out var key))
            {
                owner = s;
                ownerKey = key;
                break;
            }
        }

        if (owner is null)
        {
            // Predeclared universal (builtin / host global).
            scope.Unit.Bindings[node] = new UniversalSlot(name);
            return;
        }

        if (owner.IsModule)
        {
            int gslot = EnsureGlobal(name);
            scope.Unit.Bindings[node] = new GlobalSlot(gslot, name);
            if (!isWrite) scope.Unit.ReferencedGlobals.Add(gslot);
            return;
        }

        if (ReferenceEquals(owner.Unit, scope.Unit))
        {
            // Local to this unit (function local, parameter, or comprehension variable).
            // Defer final LocalSlot vs CellSlot decision until child closures finish marking CapturedNames.
            scope.Unit.PendingRefs.Add((node, ownerKey!, isWrite, scope));
            return;
        }

        // Captured from an enclosing non-module unit (function or module-level comprehension).
        owner.Unit.CapturedNames.Add(ownerKey!);
        // Thread the capture through every intermediate unit so nested closures receive the cell.
        int freeIdx = EnsureCaptureChain(scope.Unit, owner.Unit, ownerKey!, name);
        scope.Unit.Bindings[node] = new FreeSlot(freeIdx, name);
    }

    private static int EnsureCaptureChain(UnitBuilder consumer, UnitBuilder owner, string ownerKey, string displayName)
    {
        if (consumer.NameToFree.TryGetValue(ownerKey, out int existing)) return existing;
        CaptureSource src;
        if (ReferenceEquals(consumer.Parent, owner))
        {
            int cellIdx = EnsureCell(owner, ownerKey, displayName);
            src = new CaptureSource(FromEnclosingCell: true, Index: cellIdx);
        }
        else
        {
            int parentFree = EnsureCaptureChain(consumer.Parent!, owner, ownerKey, displayName);
            src = new CaptureSource(FromEnclosingCell: false, Index: parentFree);
        }
        int idx = consumer.Captures.Count;
        consumer.NameToFree[ownerKey] = idx;
        consumer.Captures.Add(src);
        consumer.FreeNames.Add(displayName);
        return idx;
    }

    private static int EnsureCell(UnitBuilder owner, string key, string displayName)
    {
        if (!owner.NameToCell.TryGetValue(key, out int cellIdx))
        {
            cellIdx = owner.CellNames.Count;
            owner.NameToCell[key] = cellIdx;
            owner.CellNames.Add(displayName);
        }
        return cellIdx;
    }

    private ResolvedScope FinalizeUnit(UnitBuilder unit)
    {
        // Assign dense local slots for non-captured locals and cell indices for captured locals.
        var finalLocalSlots = new Dictionary<string, int>();
        var finalLocalNames = new List<string>();
        foreach (var (key, origIdx) in unit.NameToLocal)
        {
            string displayName = unit.LocalNames[origIdx];
            if (unit.CapturedNames.Contains(key))
            {
                EnsureCell(unit, key, displayName);
            }
            else
            {
                finalLocalSlots[key] = finalLocalNames.Count;
                finalLocalNames.Add(displayName);
            }
        }

        foreach (var (node, key, _, _) in unit.PendingRefs)
        {
            if (unit.NameToCell.TryGetValue(key, out int cellIdx))
            {
                unit.Bindings[node] = new CellSlot(cellIdx, unit.CellNames[cellIdx]);
            }
            else
            {
                int slot = finalLocalSlots[key];
                unit.Bindings[node] = new LocalSlot(slot, finalLocalNames[slot]);
            }
        }

        var compCells = new Dictionary<object, int[]>(ReferenceEqualityComparer.Instance);
        foreach (var (compNode, keys) in unit.PendingComps)
        {
            var cells = new List<int>();
            foreach (var key in keys)
            {
                if (unit.NameToCell.TryGetValue(key, out int ci)) cells.Add(ci);
            }
            compCells[compNode] = [.. cells];
        }

        var paramSlots = new int[unit.ParamNames.Count];
        var paramIsCell = new bool[unit.ParamNames.Count];
        for (int i = 0; i < unit.ParamNames.Count; i++)
        {
            string pname = unit.ParamNames[i];
            if (unit.NameToCell.TryGetValue(pname, out int ci))
            {
                paramSlots[i] = ci;
                paramIsCell[i] = true;
            }
            else
            {
                paramSlots[i] = finalLocalSlots[pname];
                paramIsCell[i] = false;
            }
        }

        var refGlobals = unit.ReferencedGlobals.ToArray();
        Array.Sort(refGlobals);

        return new ResolvedScope
        {
            IsModule = unit.IsModule,
            LocalCount = finalLocalNames.Count,
            LocalNames = [.. finalLocalNames],
            CellCount = unit.CellNames.Count,
            CellNames = [.. unit.CellNames],
            Captures = [.. unit.Captures],
            FreeNames = [.. unit.FreeNames],
            ParamSlots = paramSlots,
            ParamIsCell = paramIsCell,
            ReferencedGlobalSlots = refGlobals,
            Bindings = unit.Bindings,
            ComprehensionCellIndices = compCells,
            Children = unit.Children,
            GlobalNames = _sharedGlobalNames,
        };
    }
}
