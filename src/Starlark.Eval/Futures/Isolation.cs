using System.Runtime.CompilerServices;
using Starlark.Syntax;

namespace Starlark.Eval.Futures;

/// <summary>
/// Copies values so a task shares no mutable state with the thread that started it. Arguments are deep-copied (the
/// caller's own values are never frozen), aliasing inside one call is preserved, and every copy is frozen. Results are
/// frozen in place, because the task owns them.
/// </summary>
internal static class Isolation
{
    /// <summary>Deep-copies <paramref name="value"/>. <paramref name="seen"/> maps originals to copies so aliasing survives.</summary>
    public static object? Copy(object? value, Dictionary<object, object?> seen, int depth = 0, bool freeze = false, bool captureClosures = false)
    {
        if (depth > 200) throw new StarlarkException("Cannot pass a value this deeply nested to a task");
        // Function defaults that hold functions restart the depth count, so the stack itself is checked too.
        StackGuard.Check();
        // Each value copied costs one step and counts against the memory ceiling, so a huge argument cannot be copied for free.
        ExecutionContext.Current?.Charge(1);
        switch (value)
        {
            case null or bool or string or System.Numerics.BigInteger or double or StarBytes or StarUtf16 or StarRange:
                return value;
            case StarList l:
                if (l.Frozen) return value;
                return Remember(l, seen, () =>
                {
                    var copy = new StarList();
                    seen[l] = copy;
                    foreach (var x in l.Items) copy.Add(Copy(x, seen, depth + 1, freeze, captureClosures));
                    if (freeze) copy.Freeze();
                    return copy;
                });
            case StarDict d:
                if (d.Frozen) return value;
                return Remember(d, seen, () =>
                {
                    var copy = new StarDict();
                    seen[d] = copy;
                    foreach (var kv in d.Entries) copy.Set(Copy(kv.Key, seen, depth + 1, freeze, captureClosures), Copy(kv.Value, seen, depth + 1, freeze, captureClosures));
                    if (freeze) copy.Freeze();
                    return copy;
                });
            case StarSet s:
                if (s.Frozen) return value;
                return Remember(s, seen, () =>
                {
                    var copy = new StarSet();
                    seen[s] = copy;
                    foreach (var x in s.Items) copy.Add(Copy(x, seen, depth + 1, freeze, captureClosures));
                    if (freeze) copy.Freeze();
                    return copy;
                });
            case StarTuple t:
                return Remember(t, seen, () => new StarTuple(t.Items.Select(x => Copy(x, seen, depth + 1, freeze, captureClosures)).ToArray()));
            case StarStruct st:
                return Remember(st, seen, () =>
                    new StarStruct(st.Fields.Select(kv => new KeyValuePair<string, object?>(kv.Key, Copy(kv.Value, seen, depth + 1, freeze, captureClosures))).ToList()));
            case StarRecord rec:
                return Remember(rec, seen, () =>
                {
                    var values = rec.Values.Select(x => Copy(x, seen, depth + 1, freeze, captureClosures)).ToArray();
                    return new StarRecord(rec.Type, values);
                });
            case BoundMethod { Receiver: Mutable { Frozen: false } }:
                throw new StarlarkException("A method of a list, dict or set that can still change cannot be passed to a task: pass the values instead");
            case StarEnumValue or StarEnumType or StarRecordType or TypeValue or Builtin or BoundMethod:
                return value;   // immutable, or a reference to immutable machinery
            case StarFunction f:
                return Snapshot(f, seen, captureClosures);
            case StarFuture:
                throw new StarlarkException("A future cannot be passed to a task");
            case IHostValue h:
                return h is IThreadSafeHostValue
                    ? h
                    : throw new StarlarkException($"A host value of type '{h.TypeName}' cannot be passed to a task: it is not marked IThreadSafeHostValue");
            default:
                return value;
        }
    }

    private static object? Remember(object original, Dictionary<object, object?> seen, Func<object?> make)
    {
        if (seen.TryGetValue(original, out var existing)) return existing;
        var made = make();
        seen[original] = made;
        return made;
    }

    /// <summary>Freezes a value the task produced, so it can safely cross back to the thread that collects it.</summary>
    public static object? FreezeResult(object? value)
    {
        Freezer.Freeze(value);
        return value;
    }

    /// <summary>
    /// The names a function body and its parameter defaults can read that are not its own parameters or locals: the
    /// free variables. Used to decide whether the function captures any mutable local state of a live frame.
    /// </summary>
    public static HashSet<string> FreeNames(StarFunction fn)
    {
        var free = new HashSet<string>();

        void VisitExpr(Expr e, HashSet<string> bound)
        {
            StackGuard.CheckSyntax();
            switch (e)
            {
                case BinaryExpr bin:
                    // A long chain `a + b + c + ...` nests on the left: walk it with a loop, not one call per operator.
                    var chain = bin.LeftChain;
                    VisitExpr(chain[0].Left, bound);
                    foreach (var node in chain) VisitExpr(node.Right, bound);
                    return;
                case IdentExpr id:
                    if (!fn.Locals.Contains(id.Name) && !bound.Contains(id.Name)) free.Add(id.Name);
                    return;
                case ListComprehension lc:
                {
                    var inner = new HashSet<string>(bound);
                    Interpreter.CollectTargetNames(lc.First.Variable, inner);
                    foreach (var c in lc.Rest)
                    {
                        if (c is ForClauseClause fc) Interpreter.CollectTargetNames(fc.For.Variable, inner);
                    }
                    VisitExpr(lc.First.Over, bound);   // the first iterable is evaluated outside the comprehension's own names
                    lc.First.Variable.VisitExpr(x => VisitExpr(x, inner));
                    foreach (var c in lc.Rest) c.VisitExpr(x => VisitExpr(x, inner));
                    VisitExpr(lc.Item, inner);
                    return;
                }
                case DictComprehension dc:
                {
                    var inner = new HashSet<string>(bound);
                    Interpreter.CollectTargetNames(dc.First.Variable, inner);
                    foreach (var c in dc.Rest)
                    {
                        if (c is ForClauseClause fc) Interpreter.CollectTargetNames(fc.For.Variable, inner);
                    }
                    VisitExpr(dc.First.Over, bound);
                    dc.First.Variable.VisitExpr(x => VisitExpr(x, inner));
                    foreach (var c in dc.Rest) c.VisitExpr(x => VisitExpr(x, inner));
                    VisitExpr(dc.Key, inner);
                    VisitExpr(dc.Value, inner);
                    return;
                }
                case LambdaExpr lam:
                {
                    var inner = new HashSet<string>(bound);
                    foreach (var p in lam.Parameters)
                    {
                        if (p.Name is not null) inner.Add(p.Name.Name);
                    }
                    foreach (var p in lam.Parameters) p.VisitExpr(x => VisitExpr(x, bound));   // defaults belong to the outer scope
                    VisitExpr(lam.Body, inner);
                    return;
                }
                default:
                    e.VisitExpr(x => VisitExpr(x, bound));
                    return;
            }
        }

        void VisitStmt(Stmt s, HashSet<string> bound)
        {
            StackGuard.CheckSyntax();
            if (s is DefStmt d)
            {
                s.VisitOwnExprs(x => VisitExpr(x, bound));   // parameter defaults and annotations
                var inner = new HashSet<string>(bound);
                foreach (var p in d.Parameters)
                {
                    if (p.Name is not null) inner.Add(p.Name.Name);
                }
                LocalCollector.Collect(d.Body, inner);
                VisitStmt(d.Body, inner);
                return;
            }
            s.VisitOwnExprs(x => VisitExpr(x, bound));
            s.VisitStmt(c => VisitStmt(c, bound));
        }

        var none = new HashSet<string>();
        if (fn.LambdaBody is not null) VisitExpr(fn.LambdaBody, none);
        if (fn.Body is not null) VisitStmt(fn.Body, none);
        return free;
    }

    /// <summary>
    /// Whether a function may be run in a task: it must not read variables of a frame that is still executing. A
    /// top-level function of a loaded (frozen) module reads only the module frame, whose globals are frozen.
    /// </summary>
    public static bool CapturesLiveFrame(StarFunction fn)
    {
        if (fn.Code is { } code) return code.CapturesEnclosingLocal;
        var free = FreeNames(fn);
        // Only frames below the module can be live: a module frame is handled by Snapshot (and is stable once sealed).
        for (var frame = fn.Closure; frame is not null && !frame.IsModule; frame = frame.Parent)
        {
            if (free.Any(frame.Locals.Contains)) return true;
        }
        return false;
    }

    /// <summary>
    /// A private copy of the module-level state (and, when <paramref name="captureClosures"/> is enabled, enclosing
    /// local variables) a function reads: exactly its free variables, each frozen. A function of a module that is still
    /// executing therefore sees the bindings as they are now, and nothing bound later. The copy lives in a new, sealed
    /// frame (or private <see cref="Vm.StarVal"/> globals and <see cref="Vm.VmCell"/> arrays under the bytecode VM)
    /// that no other thread writes.
    /// </summary>
    /// <remarks>
    /// The functions it reads are snapshotted too, with a worklist rather than recursion, so a chain of thousands of global
    /// functions (f1 calls f0, f2 calls f1, ...) cannot overflow the spawner's stack.
    /// </remarks>
    public static StarFunction Snapshot(StarFunction fn, Dictionary<object, object?> seen, bool captureClosures = false)
    {
        if (seen.TryGetValue(fn, out var done)) return (StarFunction)done!;
        if (fn.Code is not null) return SnapshotVm(fn, seen, captureClosures);

        var pending = new Queue<(StarFunction Original, StarFunction Copy, Frame Frame)>();
        var result = Begin(fn, seen, pending, captureClosures);
        while (pending.Count > 0)
        {
            var (original, _, frame) = pending.Dequeue();
            foreach (var name in FreeNames(original))
            {
                for (var cur = original.Closure; cur is not null; cur = cur.Parent)
                {
                    if (!cur.Locals.Contains(name)) continue;
                    if (cur.Vars.TryGetValue(name, out var value))
                    {
                        frame.Vars[name] = value is StarFunction other
                            ? (seen.TryGetValue(other, out var c) ? c : Begin(other, seen, pending, captureClosures))
                            : Copy(value, seen, 0, freeze: true, captureClosures: captureClosures);
                    }
                    break;
                }
            }
            frame.Sealed = true;
        }
        return result;
    }

    /// <summary>
    /// Snapshots a VM-compiled function using its statically computed <see cref="Vm.CodeObject.ReferencedGlobalSlots"/>
    /// and, when <paramref name="captureClosures"/> is enabled, its captured <see cref="Vm.VmCell"/> array.
    /// Functions from the same module share one private snapshot <see cref="Vm.StarVal"/> array per spawn so a chain of
    /// 20,000 global functions allocates a single globals array rather than 20,000 copies, while leaving unreferenced
    /// and not-yet-assigned slots as <see cref="Vm.StarVal.Unassigned"/>.
    /// </summary>
    private static StarFunction SnapshotVm(StarFunction fn, Dictionary<object, object?> seen, bool captureClosures)
    {
        var pending = new Queue<(StarFunction Original, Vm.StarVal[] SnapGlobals, Vm.VmCell[]? SnapFree)>();
        var result = BeginVm(fn, seen, pending, captureClosures);
        while (pending.Count > 0)
        {
            var (original, snapGlobals, snapFree) = pending.Dequeue();
            if (snapFree is not null && original.FreeVars is { } srcFree)
            {
                for (int i = 0; i < srcFree.Length; i++)
                {
                    var val = srcFree[i].Value;
                    if (val.IsUnassigned) continue;
                    if (val.Ref is StarFunction other)
                    {
                        var copiedFn = seen.TryGetValue(other, out var c)
                            ? (StarFunction)c!
                            : other.Code is not null
                                ? BeginVm(other, seen, pending, captureClosures)
                                : Snapshot(other, seen, captureClosures);
                        snapFree[i].Value = Vm.StarVal.FromRef(copiedFn);
                    }
                    else
                    {
                        snapFree[i].Value = Vm.StarVal.FromObject(Copy(val.ToObject(), seen, 0, freeze: true, captureClosures: captureClosures));
                    }
                }
            }
            var srcGlobals = original.ModuleGlobals!;
            foreach (int slot in original.Code!.ReferencedGlobalSlots)
            {
                if (!snapGlobals[slot].IsUnassigned) continue;
                var val = srcGlobals[slot];
                if (val.IsUnassigned) continue;
                if (val.Ref is StarFunction other)
                {
                    var copiedFn = seen.TryGetValue(other, out var c)
                        ? (StarFunction)c!
                        : other.Code is not null
                            ? BeginVm(other, seen, pending, captureClosures)
                            : Snapshot(other, seen, captureClosures);
                    snapGlobals[slot] = Vm.StarVal.FromRef(copiedFn);
                }
                else
                {
                    snapGlobals[slot] = Vm.StarVal.FromObject(Copy(val.ToObject(), seen, 0, freeze: true, captureClosures: captureClosures));
                }
            }
        }
        return result;
    }

    private static StarFunction BeginVm(StarFunction fn, Dictionary<object, object?> seen,
        Queue<(StarFunction Original, Vm.StarVal[] SnapGlobals, Vm.VmCell[]? SnapFree)> pending, bool captureClosures)
    {
        if (fn.Code!.CapturesEnclosingLocal && !captureClosures)
        {
            throw new StarlarkException($"A closure over variables of a function that is still running (`{fn.Name}`) cannot cross to a task: define it at module level or pass the values as arguments");
        }
        if (fn.IsTaskSafeFrozen)
        {
            seen[fn] = fn;
            return fn;
        }
        var srcGlobals = fn.ModuleGlobals!;
        if (!seen.TryGetValue(srcGlobals, out var existingGlobals))
        {
            existingGlobals = new Vm.StarVal[srcGlobals.Length];
            seen[srcGlobals] = existingGlobals;
        }
        var snapGlobals = (Vm.StarVal[])existingGlobals!;
        Vm.VmCell[]? snapFree = null;
        if (fn.FreeVars is { Length: > 0 } srcFree)
        {
            snapFree = new Vm.VmCell[srcFree.Length];
            for (int i = 0; i < snapFree.Length; i++) snapFree[i] = new Vm.VmCell();
        }
        var copy = fn.WithVmGlobalsAndFreeVars(snapGlobals, snapFree, d => Copy(d, seen, 0, freeze: true, captureClosures: captureClosures));
        seen[fn] = copy;
        pending.Enqueue((fn, snapGlobals, snapFree));
        return copy;
    }

    /// <summary>Makes the copy of one function with an empty frame, registers it, and queues the frame to be filled in.</summary>
    private static StarFunction Begin(StarFunction fn, Dictionary<object, object?> seen,
        Queue<(StarFunction Original, StarFunction Copy, Frame Frame)> pending, bool captureClosures)
    {
        if (!captureClosures && CapturesLiveFrame(fn))
        {
            throw new StarlarkException($"A closure over variables of a function that is still running (`{fn.Name}`) cannot cross to a task: define it at module level or pass the values as arguments");
        }
        HashSet<string> locals = fn.ModuleFrame.Locals;
        if (captureClosures && !fn.Closure.IsModule)
        {
            locals = new HashSet<string>(locals);
            for (var cur = fn.Closure; cur is not null && !cur.IsModule; cur = cur.Parent)
            {
                locals.UnionWith(cur.Locals);
            }
        }
        var frame = new Frame(null, locals, isModule: true);
        var copy = fn.WithClosure(frame, d => Copy(d, seen, 0, freeze: true, captureClosures: captureClosures));
        seen[fn] = copy;   // before following references, so functions that call each other terminate
        pending.Enqueue((fn, copy, frame));
        return copy;
    }
}
