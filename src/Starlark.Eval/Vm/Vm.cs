using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Starlark.Syntax;

namespace Starlark.Eval.Vm;

/// <summary>
/// Heap-frame bytecode virtual machine for Starlark. Script-to-script calls and <c>load()</c> chains execute in a
/// single loop using heap-allocated <see cref="VmFrame"/>s and a contiguous <see cref="StarVal"/> stack, so C# stack
/// depth stays constant regardless of recursion or load depth.
/// </summary>
internal static class Vm
{
    private static readonly KeyValuePair<string, object?>[] EmptyKwargs = [];
    private static readonly object UnboundMethodSentinel = new();
    private static readonly Method? ListAppendMethod = Methods.TryGetMethod(new StarList(), "append", out var m) ? m : null;
    private static readonly Method? DictGetMethod = Methods.TryGetMethod(new StarDict(), "get", out var m) ? m : null;

    /// <summary>Executes a compiled module synchronously and returns its frozen <see cref="Module"/>.</summary>
    public static Module ExecuteModule(Interpreter interp, ExecutionContext ctx, CodeObject code, bool checkCollected)
    {
        var globals = new StarVal[code.GlobalNames.Length];
        RunRoot(interp, ctx, code, globals, isEval: false);
        if (checkCollected) Futures.FutureBuiltins.CheckAllCollected(ctx);
        return FreezeModuleGlobals(code, globals);
    }

    /// <summary>Executes a compiled module asynchronously, suspending on futures and async host calls without blocking.</summary>
    public static async Task<Module> ExecuteModuleAsync(Interpreter interp, ExecutionContext ctx, CodeObject code, bool checkCollected)
    {
        var globals = new StarVal[code.GlobalNames.Length];
        await RunRootAsync(interp, ctx, code, globals, isEval: false).ConfigureAwait(false);
        if (checkCollected) Futures.FutureBuiltins.CheckAllCollected(ctx);
        return FreezeModuleGlobals(code, globals);
    }

    /// <summary>Evaluates a compiled single-expression <see cref="CodeObject"/> synchronously.</summary>
    public static object? EvalExpression(Interpreter interp, ExecutionContext ctx, CodeObject code)
    {
        var globals = new StarVal[code.GlobalNames.Length];
        return RunRoot(interp, ctx, code, globals, isEval: true).ToObject();
    }

    /// <summary>Calls a VM-compiled <see cref="StarFunction"/> synchronously from native code or tree-walker code.</summary>
    public static object? CallFunction(Interpreter interp, ExecutionContext ctx, StarFunction fn,
        IReadOnlyList<object?> args, IReadOnlyList<KeyValuePair<string, object?>> kwargs)
    {
        var state = ctx.GetOrCreateVmState();
        int baseDepth = state.FrameCount;
        int callerSp = baseDepth > 0 ? state.Frames[baseDepth - 1].Sp : 0;
        PushFunctionFrame(interp, ctx, state, fn, args, kwargs, callerSp, isContinuation: false);
        return RunLoop(interp, ctx, state, baseDepth, allowAsync: false, out _).ToObject();
    }

    /// <summary>Calls a VM-compiled <see cref="StarFunction"/> asynchronously, suspending on futures and async host calls.</summary>
    public static async Task<object?> CallFunctionAsync(Interpreter interp, ExecutionContext ctx, StarFunction fn,
        IReadOnlyList<object?> args, IReadOnlyList<KeyValuePair<string, object?>> kwargs)
    {
        var state = ctx.GetOrCreateVmState();
        int baseDepth = state.FrameCount;
        int callerSp = baseDepth > 0 ? state.Frames[baseDepth - 1].Sp : 0;
        PushFunctionFrame(interp, ctx, state, fn, args, kwargs, callerSp, isContinuation: false);
        var val = await DriveAsync(interp, ctx, state, baseDepth).ConfigureAwait(false);
        return val.ToObject();
    }

    private static StarVal RunRoot(Interpreter interp, ExecutionContext ctx, CodeObject code, StarVal[] globals, bool isEval)
    {
        var state = ctx.GetOrCreateVmState();
        int baseDepth = state.FrameCount;
        int callerSp = baseDepth > 0 ? state.Frames[baseDepth - 1].Sp : 0;
        PushModuleFrame(ctx, state, code, globals, callerSp, isLoad: false, loadId: null, loadSpec: null, savedDepth: 0, savedActive: null);
        return RunLoop(interp, ctx, state, baseDepth, allowAsync: false, out _);
    }

    private static async Task<StarVal> RunRootAsync(Interpreter interp, ExecutionContext ctx, CodeObject code, StarVal[] globals, bool isEval)
    {
        var state = ctx.GetOrCreateVmState();
        int baseDepth = state.FrameCount;
        int callerSp = baseDepth > 0 ? state.Frames[baseDepth - 1].Sp : 0;
        PushModuleFrame(ctx, state, code, globals, callerSp, isLoad: false, loadId: null, loadSpec: null, savedDepth: 0, savedActive: null);
        return await DriveAsync(interp, ctx, state, baseDepth).ConfigureAwait(false);
    }

    /// <summary>
    /// Drives the synchronous VM loop across cooperative <see cref="AwaitTaskRequest"/> suspension points.
    /// Tears down thread-static context before every <c>await</c> and re-installs it upon resumption so thread
    /// switches never leak <see cref="ExecutionContext"/>, <see cref="Strings"/>, or <see cref="MemoryBudget"/>.
    /// </summary>
    private static async Task<StarVal> DriveAsync(Interpreter interp, ExecutionContext ctx, VmState state, int baseDepth)
    {
        BuiltinOutcome? pendingResume = null;
        while (true)
        {
            AwaitTaskRequest? suspend;
            StarVal result;
            using (ExecutionContext.Enter(ctx))
            {
                if (pendingResume is not null)
                {
                    if (!ApplyBuiltinOutcome(interp, ctx, state, pendingResume.Value, allowAsync: true, out suspend))
                    {
                        // Re-suspended immediately on another task.
                        goto awaitPending;
                    }
                    pendingResume = null;
                }
                result = RunLoop(interp, ctx, state, baseDepth, allowAsync: true, out suspend);
                if (suspend is null) return result;
            }

        awaitPending:
            try
            {
                await WaitTaskWithDeadlineAsync(suspend!.Pending, ctx).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ctx.Token.IsCancellationRequested)
            {
                using (ExecutionContext.Enter(ctx)) UnwindFrames(interp, ctx, state, baseDepth, null);
                throw;
            }
            catch (ExecutionLimitException)
            {
                using (ExecutionContext.Enter(ctx)) UnwindFrames(interp, ctx, state, baseDepth, null);
                throw;
            }
            catch (Exception)
            {
                // Let Resume() inspect and surface the task's own error deterministically (e.g. lowest-index error in all_of).
            }

            using (ExecutionContext.Enter(ctx))
            {
                try
                {
                    pendingResume = suspend!.Resume();
                }
                catch (StarlarkException e)
                {
                    UnwindFrames(interp, ctx, state, baseDepth, e);
                    throw;
                }
                catch
                {
                    UnwindFrames(interp, ctx, state, baseDepth, null);
                    throw;
                }
            }
        }
    }

    private static async Task WaitTaskWithDeadlineAsync(Task task, ExecutionContext ctx)
    {
        if (task.IsCompleted) return;
        if (ctx.DeadlineTicks == 0)
        {
            await task.WaitAsync(ctx.Token).ConfigureAwait(false);
            return;
        }
        long left = ctx.DeadlineTicks - System.Diagnostics.Stopwatch.GetTimestamp();
        if (left <= 0)
        {
            throw new ExecutionLimitException("time", $"Script exceeded the time limit of {ctx.Interpreter.Timeout}");
        }
        var delay = TimeSpan.FromSeconds((double)left / System.Diagnostics.Stopwatch.Frequency);
        try
        {
            await task.WaitAsync(delay, ctx.Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new ExecutionLimitException("time", $"Script exceeded the time limit of {ctx.Interpreter.Timeout}");
        }
    }

    private static Module FreezeModuleGlobals(CodeObject code, StarVal[] globals)
    {
        var dict = new Dictionary<string, object?>(code.GlobalNames.Length);
        bool allSafe = true;
        for (int i = 0; i < code.GlobalNames.Length; i++)
        {
            if (!globals[i].IsUnassigned)
            {
                var obj = globals[i].ToObject();
                Freezer.Freeze(obj);
                dict[code.GlobalNames[i]] = obj;
                if (allSafe && !IsDirectlyTaskSafe(obj)) allSafe = false;
            }
        }
        if (allSafe)
        {
            for (int i = 0; i < globals.Length; i++)
            {
                if (globals[i].Ref is StarFunction { Code: { CapturesEnclosingLocal: false } } sf && AllDefaultsTaskSafe(sf.ValDefaults!))
                {
                    sf.IsTaskSafeFrozen = true;
                }
            }
        }
        return new Module(dict);
    }

    private static bool AllDefaultsTaskSafe(StarVal[] defaults)
    {
        for (int i = 0; i < defaults.Length; i++)
        {
            var d = defaults[i];
            if (d.IsUnassigned || d.Ref is null) continue;
            if (!IsDirectlyTaskSafe(d.Ref)) return false;
        }
        return true;
    }

    private static bool IsDirectlyTaskSafe(object? obj) => obj switch
    {
        null or bool or string or System.Numerics.BigInteger or double or StarBytes or StarUtf16 or StarRange
            or StarFunction or Builtin or TypeValue or StarRecordType or StarEnumType or StarEnumValue
            or IThreadSafeHostValue => true,
        _ when ReferenceEquals(obj, Interpreter.Missing.Value) => true,
        _ => false,
    };

    // ---------------------------------------------------------------- frame setup

    private static void PushModuleFrame(ExecutionContext ctx, VmState state, CodeObject code, StarVal[] globals,
        int baseSp, bool isLoad, string? loadId, LoadSpec? loadSpec, int savedDepth, object[]? savedActive)
    {
        int localsBase = baseSp;
        int stackBase = localsBase + code.LocalCount;
        state.EnsureStack(stackBase + code.MaxStack);
        state.EnsureFrame(state.FrameCount + 1);
        state.EnsureIterator(state.IterCount + code.MaxIterators);

        if (code.LocalCount > 0) Array.Clear(state.Stack, localsBase, code.LocalCount);
        VmCell[]? cells = null;
        if (code.CellCount > 0)
        {
            cells = new VmCell[code.CellCount];
            for (int i = 0; i < cells.Length; i++) cells[i] = new VmCell();
        }

        state.Frames[state.FrameCount++] = new VmFrame
        {
            Code = code,
            ModuleGlobals = globals,
            Cells = cells,
            FreeVars = null,
            Function = null,
            LocalsBase = localsBase,
            StackBase = stackBase,
            Sp = stackBase,
            Pc = 0,
            IterBase = state.IterCount,
            SpawnedBefore = ctx.Spawned.Count,
            TrackedDecl = null,
            IsLoadFrame = isLoad,
            LoadModuleId = loadId,
            PendingLoadSpec = loadSpec,
            SavedDepth = savedDepth,
            SavedActive = savedActive,
        };
    }

    private static void PushFunctionFrame(Interpreter interp, ExecutionContext ctx, VmState state, StarFunction fn,
        IReadOnlyList<object?> args, IReadOnlyList<KeyValuePair<string, object?>> kwargs,
        int baseSp, bool isContinuation)
    {
        CheckCallDepthAndRecursion(interp, ctx, fn, out object? trackedDecl);
        var code = fn.Code!;
        int localsBase = baseSp;
        int stackBase = localsBase + code.LocalCount;
        state.EnsureStack(stackBase + code.MaxStack);
        state.EnsureFrame(state.FrameCount + 1);
        state.EnsureIterator(state.IterCount + code.MaxIterators);

        if (code.LocalCount > 0) Array.Clear(state.Stack, localsBase, code.LocalCount);
        VmCell[]? cells = null;
        if (code.CellCount > 0)
        {
            cells = new VmCell[code.CellCount];
            for (int i = 0; i < cells.Length; i++) cells[i] = new VmCell();
        }

        try
        {
            BindArgumentsGeneral(fn, code, args, kwargs, state.Stack, localsBase, cells);
            CheckParameterTypesVm(fn, code, state.Stack, localsBase, cells);
        }
        catch
        {
            if (trackedDecl is not null) ctx.Active.Remove(trackedDecl);
            throw;
        }

        ctx.Depth++;
        state.Frames[state.FrameCount++] = new VmFrame
        {
            Code = code,
            ModuleGlobals = fn.ModuleGlobals!,
            Cells = cells,
            FreeVars = fn.FreeVars,
            Function = fn,
            LocalsBase = localsBase,
            StackBase = stackBase,
            Sp = stackBase,
            Pc = 0,
            IterBase = state.IterCount,
            SpawnedBefore = ctx.Spawned.Count,
            TrackedDecl = trackedDecl,
            IsContinuationCall = isContinuation,
        };
    }

    /// <summary>Fast-path positional-only push directly from the caller's operand stack with zero intermediate allocations.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PushFunctionFramePositional(Interpreter interp, ExecutionContext ctx, VmState state, StarFunction fn,
        int argsStart, int argc, int newLocalsBase)
    {
        CheckCallDepthAndRecursion(interp, ctx, fn, out object? trackedDecl);
        var code = fn.Code!;
        var ps = fn.Params.Params;
        var idx = fn.Params.Indices;

        if (idx.Args is not null || idx.Kwargs is not null || argc > idx.NumPositional)
        {
            // Fall back to general binding for *args, **kwargs, or excess positional error.
            var argObjs = new object?[argc];
            for (int i = 0; i < argc; i++) argObjs[i] = state.Stack[argsStart + i].ToObject();
            if (trackedDecl is not null) ctx.Active.Remove(trackedDecl);
            PushFunctionFrame(interp, ctx, state, fn, argObjs, EmptyKwargs, newLocalsBase, isContinuation: false);
            return;
        }

        int stackBase = newLocalsBase + code.LocalCount;
        state.EnsureStack(stackBase + code.MaxStack);
        state.EnsureFrame(state.FrameCount + 1);
        state.EnsureIterator(state.IterCount + code.MaxIterators);

        var stack = state.Stack;
        if (code.LocalCount > 0) Array.Clear(stack, newLocalsBase, code.LocalCount);
        VmCell[]? cells = null;
        if (code.CellCount > 0)
        {
            cells = new VmCell[code.CellCount];
            for (int i = 0; i < cells.Length; i++) cells[i] = new VmCell();
        }

        try
        {
            var paramSlots = code.ParamSlots;
            var paramIsCell = code.ParamIsCell;
            var defaults = fn.ValDefaults!;
            for (int i = 0; i < ps.Count; i++)
            {
                StarVal val;
                if (i < argc)
                {
                    val = stack[argsStart + i];
                }
                else
                {
                    val = defaults[i];
                    if (val.IsUnassigned)
                    {
                        throw new StarlarkException($"Missing parameter `{ps[i].Ident.Name}` for call to `{fn.Name}`");
                    }
                }

                if (paramIsCell[i]) cells![paramSlots[i]].Value = val;
                else stack[newLocalsBase + paramSlots[i]] = val;
            }
            if (fn.ParamTypes is not null) CheckParameterTypesVm(fn, code, stack, newLocalsBase, cells);
        }
        catch
        {
            if (trackedDecl is not null) ctx.Active.Remove(trackedDecl);
            throw;
        }

        ctx.Depth++;
        state.Frames[state.FrameCount++] = new VmFrame
        {
            Code = code,
            ModuleGlobals = fn.ModuleGlobals!,
            Cells = cells,
            FreeVars = fn.FreeVars,
            Function = fn,
            LocalsBase = newLocalsBase,
            StackBase = stackBase,
            Sp = stackBase,
            Pc = 0,
            IterBase = state.IterCount,
            SpawnedBefore = ctx.Spawned.Count,
            TrackedDecl = trackedDecl,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CheckCallDepthAndRecursion(Interpreter interp, ExecutionContext ctx, StarFunction fn, out object? trackedDecl)
    {
        bool recursion = interp.Dialect.EnableRecursion;
        int limit = interp.MaxCallDepth;
        if (ctx.IsTask && ctx.Depth < limit && ctx.Depth >= Futures.FutureLimits.MaxTaskCallDepth)
        {
            throw new StarlarkException(
                $"Task call depth exceeded: a task's call chain, counting the calls of the code that started it, may be at most {Futures.FutureLimits.MaxTaskCallDepth} deep");
        }
        if (ctx.Depth >= limit)
        {
            throw new StarlarkException(recursion
                ? $"Starlark stack overflow: more than {ctx.Depth} nested calls"
                : "Maximum call depth exceeded");
        }
        if (!recursion)
        {
            if (!ctx.Active.Add(fn.Decl))
            {
                throw new StarlarkException($"Function `{fn.Name}` was called recursively: recursion is not allowed in Starlark");
            }
            trackedDecl = fn.Decl;
        }
        else
        {
            trackedDecl = null;
        }
    }

    private static void BindArgumentsGeneral(StarFunction fn, CodeObject code, IReadOnlyList<object?> args,
        IReadOnlyList<KeyValuePair<string, object?>> kwargs, StarVal[] stack, int localsBase, VmCell[]? cells)
    {
        var ps = fn.Params.Params;
        var idx = fn.Params.Indices;
        var paramSlots = code.ParamSlots;
        var paramIsCell = code.ParamIsCell;
        var defaults = fn.ValDefaults!;

        if (kwargs.Count == 0 && idx.Args is null && idx.Kwargs is null && args.Count <= idx.NumPositional)
        {
            for (int i = 0; i < ps.Count; i++)
            {
                StarVal sv;
                if (i < args.Count)
                {
                    sv = StarVal.FromObject(args[i]);
                }
                else
                {
                    sv = defaults[i];
                    if (sv.IsUnassigned)
                    {
                        throw new StarlarkException($"Missing parameter `{ps[i].Ident.Name}` for call to `{fn.Name}`");
                    }
                }

                if (paramIsCell[i]) cells![paramSlots[i]].Value = sv;
                else stack[localsBase + paramSlots[i]] = sv;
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
            var rest = new object?[Math.Max(0, args.Count - idx.NumPositional)];
            for (int i = 0; i < rest.Length; i++) rest[i] = args[idx.NumPositional + i];
            bound[ai] = new StarTuple(rest);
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
                if (isSet[target]) throw new StarlarkException($"Argument `{name}` of `{fn.Name}` was supplied more than once");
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
            StarVal sv;
            if (isSet[i])
            {
                sv = StarVal.FromObject(bound[i]);
            }
            else
            {
                sv = defaults[i];
                if (sv.IsUnassigned)
                {
                    throw new StarlarkException($"Missing parameter `{ps[i].Ident.Name}` for call to `{fn.Name}`");
                }
            }
            if (paramIsCell[i]) cells![paramSlots[i]].Value = sv;
            else stack[localsBase + paramSlots[i]] = sv;
        }
    }

    private static void CheckParameterTypesVm(StarFunction fn, CodeObject code, StarVal[] stack, int localsBase, VmCell[]? cells)
    {
        var types = fn.ParamTypes;
        if (types is null) return;
        var ps = fn.Params.Params;
        for (int i = 0; i < ps.Count; i++)
        {
            if (types[i] is not { } ty) continue;
            var sv = code.ParamIsCell[i] ? cells![code.ParamSlots[i]].Value : stack[localsBase + code.ParamSlots[i]];
            var value = sv.ToObject();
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

    // ---------------------------------------------------------------- main dispatch loop

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static StarVal RunLoop(Interpreter interp, ExecutionContext ctx, VmState state, int baseDepth,
        bool allowAsync, out AwaitTaskRequest? suspendedRequest)
    {
        suspendedRequest = null;
        bool suspended = false;
        long maxSteps = ctx.MaxSteps;
        int stepBatch = maxSteps > 0 ? (int)Math.Min(1024L, Math.Max(0L, maxSteps - ctx.Steps)) : 1024;
        int stepBatchLeft = stepBatch;
        var debugger = interp.Debugger;
        var profiler = interp.Profiler;
        var jitCompiler = interp.JitCompiler;
        bool hasHooks = debugger is not null || profiler is not null;
        int lastDebugLine = -1;
        CodeObject? lastDebugCode = null;

        // Hoisted frame registers — spilled back to state.Frames[frameIdx] only on call, yield, or error.
        int frameIdx = state.FrameCount - 1;
        ref var curFrame = ref state.Frames[frameIdx];
        var codeObj = curFrame.Code;
        var code = codeObj.Code;
        var consts = codeObj.Constants;
        var globals = curFrame.ModuleGlobals;
        var cells = curFrame.Cells;
        var freeVars = curFrame.FreeVars;
        var stack = state.Stack;
        int localsBase = curFrame.LocalsBase;
        int sp = curFrame.Sp;
        int pc = curFrame.Pc;

        StarVal returnValue = StarVal.None;

        try
        {
            dispatch:
            while (true)
            {
                if (--stepBatchLeft < 0)
                {
                    ctx.Steps += stepBatch + 1;
                    stepBatch = 0;
                    stepBatchLeft = 0;
                    if (maxSteps > 0 && ctx.Steps > maxSteps)
                    {
                        throw new ExecutionLimitException("steps", $"Script exceeded the limit of {ctx.ReportedMaxSteps} steps");
                    }
                    ctx.PollNow();
                    stepBatch = maxSteps > 0 ? (int)Math.Min(1024L, Math.Max(0L, maxSteps - ctx.Steps)) : 1024;
                    stepBatchLeft = stepBatch;
                }

                if (hasHooks)
                {
                    curFrame.Pc = pc;
                    curFrame.Sp = sp;
                    RunDebugAndProfileHook(ctx, state, codeObj, pc, debugger, profiler, ref lastDebugCode, ref lastDebugLine, stepBatch - stepBatchLeft);
                }

                var op = (Opcode)code[pc++];
                switch (op)
                {
                    case Opcode.Nop:
                        break;

                    case Opcode.Const:
                    {
                        int k = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        stack[sp++] = consts[k];
                        break;
                    }

                    case Opcode.None:
                        stack[sp++] = StarVal.None;
                        break;

                    case Opcode.True:
                        stack[sp++] = StarVal.True;
                        break;

                    case Opcode.False:
                        stack[sp++] = StarVal.False;
                        break;

                    case Opcode.Ellipsis:
                        stack[sp++] = StarVal.FromRef(EllipsisMarker.Instance);
                        break;

                    case Opcode.SmallInt:
                    {
                        int n = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        stack[sp++] = StarVal.FromInt64(n);
                        break;
                    }

                    case Opcode.LoadLocal:
                    {
                        int s = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        var v = stack[localsBase + s];
                        if (v.IsUnassigned) throw UnassignedLocal(codeObj.LocalNames[s]);
                        stack[sp++] = v;
                        break;
                    }

                    case Opcode.StoreLocal:
                    {
                        int s = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        stack[localsBase + s] = stack[--sp];
                        break;
                    }

                    case Opcode.IncLocal:
                    {
                        int s = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        int delta = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc + 4, 4));
                        pc += 8;
                        ref var slot = ref stack[localsBase + s];
                        if (slot.IsInt64)
                        {
                            long sum = unchecked(slot.Bits + delta);
                            if (((slot.Bits ^ sum) & (delta ^ sum)) >= 0)
                            {
                                slot = StarVal.FromInt64(sum);
                                break;
                            }
                        }
                        if (slot.IsUnassigned) throw UnassignedLocal(codeObj.LocalNames[s]);
                        slot = ExecInPlace(AssignOp.Add, slot, StarVal.FromInt64(delta));
                        break;
                    }

                    case Opcode.LoadCell:
                    {
                        int c = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        var v = cells![c].Value;
                        if (v.IsUnassigned) throw UnassignedLocal(codeObj.CellNames[c]);
                        stack[sp++] = v;
                        break;
                    }

                    case Opcode.StoreCell:
                    {
                        int c = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        cells![c].Value = stack[--sp];
                        break;
                    }

                    case Opcode.NewCell:
                    {
                        int c = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        cells![c] = new VmCell();
                        break;
                    }

                    case Opcode.LoadFree:
                    {
                        int f = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        var v = freeVars![f].Value;
                        if (v.IsUnassigned) throw UnassignedLocal(codeObj.FreeNames[f]);
                        stack[sp++] = v;
                        break;
                    }

                    case Opcode.LoadGlobal:
                    {
                        int g = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        var v = globals[g];
                        if (v.IsUnassigned) throw UnassignedGlobal(codeObj.GlobalNames[g]);
                        stack[sp++] = v;
                        break;
                    }

                    case Opcode.StoreGlobal:
                    {
                        int g = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        globals[g] = stack[--sp];
                        break;
                    }

                    case Opcode.LoadUniversal:
                    {
                        int k = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        string name = (string)consts[k].Ref!;
                        stack[sp++] = StarVal.FromObject(interp.LookupUniversal(name));
                        break;
                    }

                    // ---------------- stack

                    case Opcode.Pop:
                        sp--;
                        break;

                    case Opcode.Dup:
                        stack[sp] = stack[sp - 1];
                        sp++;
                        break;

                    case Opcode.Dup2:
                        stack[sp] = stack[sp - 2];
                        stack[sp + 1] = stack[sp - 1];
                        sp += 2;
                        break;

                    case Opcode.Swap:
                        (stack[sp - 2], stack[sp - 1]) = (stack[sp - 1], stack[sp - 2]);
                        break;

                    case Opcode.Rot3:
                    {
                        // [a, b, c] -> [b, c, a]
                        var a = stack[sp - 3];
                        stack[sp - 3] = stack[sp - 2];
                        stack[sp - 2] = stack[sp - 1];
                        stack[sp - 1] = a;
                        break;
                    }

                    // ---------------- operators

                    case Opcode.Add:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.Add(stack[sp - 1], b);
                        break;
                    }

                    case Opcode.Sub:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.Sub(stack[sp - 1], b);
                        break;
                    }

                    case Opcode.Mul:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.Mul(stack[sp - 1], b);
                        break;
                    }

                    case Opcode.Div:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.Div(stack[sp - 1], b);
                        break;
                    }

                    case Opcode.FloorDiv:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.FloorDiv(stack[sp - 1], b);
                        break;
                    }

                    case Opcode.Mod:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.Mod(stack[sp - 1], b);
                        break;
                    }

                    case Opcode.Shl:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.Shl(stack[sp - 1], b);
                        break;
                    }

                    case Opcode.Shr:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.Shr(stack[sp - 1], b);
                        break;
                    }

                    case Opcode.BitAnd:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.BitAnd(stack[sp - 1], b);
                        break;
                    }

                    case Opcode.BitOr:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.BitOr(stack[sp - 1], b);
                        break;
                    }

                    case Opcode.BitXor:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.BitXor(stack[sp - 1], b);
                        break;
                    }

                    case Opcode.Neg:
                        stack[sp - 1] = StarVal.Neg(stack[sp - 1]);
                        break;

                    case Opcode.Plus:
                        stack[sp - 1] = StarVal.Plus(stack[sp - 1]);
                        break;

                    case Opcode.BitNot:
                        stack[sp - 1] = StarVal.BitNot(stack[sp - 1]);
                        break;

                    case Opcode.Not:
                        stack[sp - 1] = StarVal.FromBool(!stack[sp - 1].Truthy());
                        break;

                    case Opcode.Eq:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.FromBool(StarVal.Equal(stack[sp - 1], b));
                        break;
                    }

                    case Opcode.Ne:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.FromBool(!StarVal.Equal(stack[sp - 1], b));
                        break;
                    }

                    case Opcode.Lt:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.FromBool(StarVal.Compare(stack[sp - 1], b, "<") < 0);
                        break;
                    }

                    case Opcode.Le:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.FromBool(StarVal.Compare(stack[sp - 1], b, "<=") <= 0);
                        break;
                    }

                    case Opcode.Gt:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.FromBool(StarVal.Compare(stack[sp - 1], b, ">") > 0);
                        break;
                    }

                    case Opcode.Ge:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.FromBool(StarVal.Compare(stack[sp - 1], b, ">=") >= 0);
                        break;
                    }

                    case Opcode.In:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.FromBool(Ops.Contains(b.ToObject(), stack[sp - 1].ToObject()));
                        break;
                    }

                    case Opcode.NotIn:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = StarVal.FromBool(!Ops.Contains(b.ToObject(), stack[sp - 1].ToObject()));
                        break;
                    }

                    case Opcode.InPlaceOp:
                    {
                        var assignOp = (AssignOp)BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        var rhs = stack[--sp];
                        stack[sp - 1] = ExecInPlace(assignOp, stack[sp - 1], rhs);
                        break;
                    }

                    // ---------------- control flow

                    case Opcode.Jump:
                        pc = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        break;

                    case Opcode.JumpIfFalse:
                    {
                        int target = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        if (!stack[--sp].Truthy()) pc = target;
                        break;
                    }

                    case Opcode.JumpIfTrue:
                    {
                        int target = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        if (stack[--sp].Truthy()) pc = target;
                        break;
                    }

                    case Opcode.JumpIfFalseOrPop:
                    {
                        int target = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        if (!stack[sp - 1].Truthy()) pc = target;
                        else sp--;
                        break;
                    }

                    case Opcode.JumpIfTrueOrPop:
                    {
                        int target = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        if (stack[sp - 1].Truthy()) pc = target;
                        else sp--;
                        break;
                    }

                    // ---------------- iteration

                    case Opcode.IterPush:
                    {
                        var iterable = stack[--sp];
                        state.EnsureIterator(state.IterCount + 1);
                        state.Iterators[state.IterCount++] = VmIterator.Create(iterable);
                        break;
                    }

                    case Opcode.ForRangePush:
                    {
                        int argc = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        int argStart = sp - argc;
                        if (interp.HasDefaultRange)
                        {
                            if (argc == 1 && stack[argStart].IsInt64)
                            {
                                long stop = stack[argStart].Bits;
                                sp = argStart;
                                state.EnsureIterator(state.IterCount + 1);
                                state.Iterators[state.IterCount++] = VmIterator.CreateInt64Range(0, stop, 1);
                                break;
                            }
                            if (argc == 2 && stack[argStart].IsInt64 && stack[argStart + 1].IsInt64)
                            {
                                long start = stack[argStart].Bits;
                                long stop = stack[argStart + 1].Bits;
                                sp = argStart;
                                state.EnsureIterator(state.IterCount + 1);
                                state.Iterators[state.IterCount++] = VmIterator.CreateInt64Range(start, stop, 1);
                                break;
                            }
                            if (argc == 3 && stack[argStart].IsInt64 && stack[argStart + 1].IsInt64
                                && stack[argStart + 2].IsInt64 && stack[argStart + 2].Bits != 0)
                            {
                                long start = stack[argStart].Bits;
                                long stop = stack[argStart + 1].Bits;
                                long step = stack[argStart + 2].Bits;
                                sp = argStart;
                                state.EnsureIterator(state.IterCount + 1);
                                state.Iterators[state.IterCount++] = VmIterator.CreateInt64Range(start, stop, step);
                                break;
                            }
                        }
                        // Fallback for non-int64 args, zero step, or shadowed/redefined host `range`.
                        var rArgs = new object?[argc];
                        for (int i = 0; i < argc; i++) rArgs[i] = stack[argStart + i].ToObject();
                        sp = argStart;
                        var rangeFn = interp.LookupUniversal("range");
                        if (rangeFn is not ICallable rangeCallable)
                        {
                            throw new StarlarkException($"Operation `call()` not supported on type '{Types.Name(rangeFn)}': not callable");
                        }
                        var rangeVal = rangeCallable.Call(interp, rArgs, EmptyKwargs);
                        state.EnsureIterator(state.IterCount + 1);
                        state.Iterators[state.IterCount++] = VmIterator.Create(StarVal.FromObject(rangeVal));
                        break;
                    }

                    case Opcode.IterNext:
                    {
                        int endTarget = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        ref var it = ref state.Iterators[state.IterCount - 1];
                        if (it.MoveNext(out var next))
                        {
                            stack[sp++] = next;
                        }
                        else
                        {
                            it.Close();
                            state.IterCount--;
                            pc = endTarget;
                        }
                        break;
                    }

                    case Opcode.IterPop:
                    {
                        state.Iterators[--state.IterCount].Close();
                        break;
                    }

                    // ---------------- containers, indexing, attributes, unpacking

                    case Opcode.MakeList:
                    {
                        int count = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        int start = sp - count;
                        var list = count == 0 ? new StarList() : new StarList(stack.AsSpan(start, count));
                        sp = start;
                        stack[sp++] = StarVal.FromRef(list);
                        break;
                    }

                    case Opcode.MakeTuple:
                    {
                        int count = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        if (count == 0)
                        {
                            stack[sp++] = StarVal.FromRef(StarTuple.Empty);
                        }
                        else
                        {
                            var items = new object?[count];
                            int start = sp - count;
                            for (int i = 0; i < count; i++) items[i] = stack[start + i].ToObject();
                            sp = start;
                            stack[sp++] = StarVal.FromRef(new StarTuple(items));
                        }
                        break;
                    }

                    case Opcode.MakeDict:
                    {
                        int pairCount = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        var dict = new StarDict();
                        int start = sp - pairCount * 2;
                        for (int i = 0; i < pairCount; i++)
                        {
                            var k = stack[start + i * 2].ToObject();
                            if (dict.ContainsKey(k)) throw new StarlarkException($"Duplicate dictionary key `{Repr.Of(k)}`");
                            dict.Set(k, stack[start + i * 2 + 1].ToObject());
                        }
                        sp = start;
                        stack[sp++] = StarVal.FromRef(dict);
                        break;
                    }

                    case Opcode.DictCheckDup:
                    {
                        var dict = (StarDict)stack[sp - 2].Ref!;
                        var key = stack[sp - 1].ToObject();
                        if (dict.ContainsKey(key)) throw new StarlarkException($"Duplicate dictionary key `{Repr.Of(key)}`");
                        break;
                    }

                    case Opcode.ListAppend:
                    {
                        int depth = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        var item = stack[--sp];
                        var list = (StarList)stack[sp - 1 - depth].Ref!;
                        list.AddVal(item);
                        break;
                    }

                    case Opcode.DictSet:
                    {
                        int depth = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        var val = stack[--sp].ToObject();
                        var key = stack[--sp].ToObject();
                        var dict = (StarDict)stack[sp - 1 - depth].Ref!;
                        dict.Set(key, val);
                        break;
                    }

                    case Opcode.Index:
                    {
                        var index = stack[--sp];
                        var target = stack[sp - 1];
                        // Fast path: list[int] and tuple[int] without BigInteger boxing.
                        if (index.IsInt64 && target.Ref is StarList list)
                        {
                            long idx = index.Bits;
                            int len = list.Count;
                            if (idx < 0) idx += len;
                            if ((ulong)idx < (ulong)len)
                            {
                                stack[sp - 1] = list.GetVal((int)idx);
                                break;
                            }
                        }
                        else if (index.IsInt64 && target.Ref is StarTuple tuple)
                        {
                            long idx = index.Bits;
                            int len = tuple.Items.Length;
                            if (idx < 0) idx += len;
                            if ((ulong)idx < (ulong)len)
                            {
                                stack[sp - 1] = StarVal.FromObject(tuple.Items[(int)idx]);
                                break;
                            }
                        }
                        var tObj = target.ToObject();
                        var iObj = index.ToObject();
                        stack[sp - 1] = StarVal.FromObject(
                            TypeEval.IsParametrizable(tObj) ? TypeEval.Parametrize(tObj, iObj) : Ops.Index(tObj, iObj));
                        break;
                    }

                    case Opcode.Index2:
                    {
                        var second = stack[--sp].ToObject();
                        var first = stack[--sp].ToObject();
                        var tObj = stack[sp - 1].ToObject();
                        var pair = new StarTuple([first, second]);
                        stack[sp - 1] = StarVal.FromObject(
                            TypeEval.IsParametrizable(tObj) ? TypeEval.Parametrize(tObj, pair) : Ops.Index(tObj, pair));
                        break;
                    }

                    case Opcode.SetIndex:
                    {
                        var val = stack[--sp];
                        var index = stack[--sp];
                        var target = stack[--sp];
                        if (index.IsInt64 && target.Ref is StarList list)
                        {
                            long idx = index.Bits;
                            int len = list.Count;
                            if (idx < 0) idx += len;
                            if ((ulong)idx < (ulong)len)
                            {
                                list.SetVal((int)idx, val);
                                break;
                            }
                        }
                        Ops.SetIndex(target.ToObject(), index.ToObject(), val.ToObject());
                        break;
                    }

                    case Opcode.Slice:
                    {
                        var step = stack[--sp].ToObject();
                        var stop = stack[--sp].ToObject();
                        var start = stack[--sp].ToObject();
                        var target = stack[sp - 1].ToObject();
                        stack[sp - 1] = StarVal.FromObject(Ops.Slice(target, start, stop, step));
                        break;
                    }

                    case Opcode.GetAttr:
                    {
                        int k = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        int icSlot = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc + 4, 4));
                        pc += 8;
                        string field = (string)consts[k].Ref!;
                        var targetRef = stack[sp - 1].Ref;
                        if (targetRef is StarRecord rec)
                        {
                            var ic = codeObj.AttrCaches[icSlot];
                            if (ic is not null && ReferenceEquals(ic.RecordType, rec.Type))
                            {
                                stack[sp - 1] = StarVal.FromObject(rec.Values[ic.FieldIndex]);
                                break;
                            }
                            int fi = rec.Type.FindFieldIndex(field);
                            if (fi >= 0)
                            {
                                codeObj.AttrCaches[icSlot] = new AttrIcEntry(null, rec.Type, fi, null);
                                stack[sp - 1] = StarVal.FromObject(rec.Values[fi]);
                                break;
                            }
                        }
                        stack[sp - 1] = StarVal.FromObject(Methods.GetAttr(stack[sp - 1].ToObject(), field));
                        break;
                    }

                    case Opcode.SetAttr:
                    {
                        int k = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        string field = (string)consts[k].Ref!;
                        _ = stack[--sp];
                        var owner = stack[--sp].ToObject();
                        if (owner is StarModule) throw new StarlarkException(StarModule.CannotAssign(field));
                        throw new StarlarkException(
                            $"Cannot assign to field `{field}` of a value of type '{Types.Name(owner)}': not supported");
                    }

                    case Opcode.Unpack:
                    {
                        int count = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        var val = stack[--sp].ToObject();
                        if (Ops.KnownLength(val) is { } known && known != count)
                        {
                            throw new StarlarkException(known < count
                                ? $"Too few values to unpack (got {known}, expected {count}): length mismatch"
                                : $"Too many values to unpack (got {known}, expected {count}): length mismatch");
                        }
                        var items = Ops.Materialize(val);
                        if (items.Count != count)
                        {
                            throw new StarlarkException(items.Count < count
                                ? $"Too few values to unpack (got {items.Count}, expected {count}): length mismatch"
                                : $"Too many values to unpack (got {items.Count}, expected {count}): length mismatch");
                        }
                        state.EnsureStack(sp + count);
                        stack = state.Stack;
                        for (int i = count - 1; i >= 0; i--) stack[sp++] = StarVal.FromObject(items[i]);
                        break;
                    }

                    case Opcode.FormatF:
                    {
                        int fmtIdx = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        int count = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc + 4, 4));
                        pc += 8;
                        string fmt = (string)consts[fmtIdx].Ref!;
                        List<object?> values = [with(capacity: count)];
                        int start = sp - count;
                        for (int i = 0; i < count; i++) values.Add(stack[start + i].ToObject());
                        sp = start;
                        stack[sp++] = StarVal.FromRef(StringFormat.Format(fmt, values, []));
                        break;
                    }

                    // ---------------- runtime type annotations

                    case Opcode.ToType:
                        stack[sp - 1] = StarVal.FromRef(TypeEval.ToTy(stack[sp - 1].ToObject()));
                        break;

                    case Opcode.CheckAssignType:
                    {
                        var ty = (Ty)stack[--sp].Ref!;
                        var value = stack[sp - 1].ToObject();
                        if (!ty.Matches(value))
                        {
                            throw new StarlarkException(
                                $"Value `{Repr.Of(value)}` of type `{Types.Name(value)}` does not match the type annotation `{ty}` for assignment");
                        }
                        break;
                    }

                    // ---------------- functions & calls

                    case Opcode.MakeFunction:
                    {
                        int nestedIdx = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        int flags = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc + 4, 4));
                        pc += 8;

                        var childCode = codeObj.NestedCodes[nestedIdx];
                        bool hasParamTypes = (flags & 1) != 0;
                        bool hasReturnType = (flags & 2) != 0;

                        Ty? returnType = hasReturnType ? (Ty)stack[--sp].Ref! : null;
                        Ty?[]? paramTypes = null;
                        int pcount = childCode.DefaultCount;
                        if (hasParamTypes)
                        {
                            paramTypes = new Ty?[pcount];
                            for (int i = pcount - 1; i >= 0; i--)
                            {
                                var sv = stack[--sp];
                                paramTypes[i] = sv.IsNone ? null : (Ty)sv.Ref!;
                            }
                        }

                        var valDefaults = pcount == 0 ? Array.Empty<StarVal>() : new StarVal[pcount];
                        for (int i = pcount - 1; i >= 0; i--)
                        {
                            var sv = stack[--sp];
                            valDefaults[i] = ReferenceEquals(sv.Ref, Interpreter.Missing.Value) ? default : sv;
                        }

                        if (paramTypes is not null)
                        {
                            var defs = childCode.Params!;
                            for (int i = 0; i < paramTypes.Length; i++)
                            {
                                if (paramTypes[i] is { } pt && !valDefaults[i].IsUnassigned)
                                {
                                    var defObj = valDefaults[i].ToObject();
                                    if (!pt.Matches(defObj))
                                    {
                                        Annotations.Check(pt, defObj, "argument", defs.Params[i].Ident.Name);
                                    }
                                }
                            }
                        }

                        VmCell[]? captured = null;
                        if (childCode.Captures.Length > 0)
                        {
                            captured = new VmCell[childCode.Captures.Length];
                            for (int i = 0; i < captured.Length; i++)
                            {
                                var src = childCode.Captures[i];
                                captured[i] = src.FromEnclosingCell ? cells![src.Index] : freeVars![src.Index];
                            }
                        }

                        var fn = new StarFunction(childCode, valDefaults, globals, captured, interp)
                        {
                            ParamTypes = paramTypes,
                            ReturnType = returnType,
                        };
                        stack[sp++] = StarVal.FromRef(fn);
                        break;
                    }

                    case Opcode.CallPos:
                    {
                        int argc = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        int calleePos = sp - argc - 1;
                        var calleeVal = stack[calleePos];
                        var calleeObj = calleeVal.Ref;

                        if (calleeObj is StarFunction sf && sf.Code is not null)
                        {
                            if (jitCompiler is not null && !hasHooks && TryInvokeJit(jitCompiler, ctx, sf, stack, calleePos + 1, argc, ref stepBatch, ref stepBatchLeft, maxSteps, out var jitRes))
                            {
                                sp = calleePos;
                                stack[sp++] = jitRes;
                                break;
                            }
                            if (profiler is not null) profiler.RecordCall(sf.Code);
                            // Spill caller frame (return value will overwrite calleePos).
                            curFrame.Pc = pc;
                            curFrame.Sp = calleePos;
                            // Allocate callee locals starting at sp so args at [calleePos+1 .. sp) stay intact during binding.
                            PushFunctionFramePositional(interp, ctx, state, sf, calleePos + 1, argc, sp);
                            // Reload hoisted frame registers to callee!
                            frameIdx = state.FrameCount - 1;
                            curFrame = ref state.Frames[frameIdx];
                            codeObj = curFrame.Code;
                            code = codeObj.Code;
                            consts = codeObj.Constants;
                            globals = curFrame.ModuleGlobals;
                            cells = curFrame.Cells;
                            freeVars = curFrame.FreeVars;
                            stack = state.Stack;
                            localsBase = curFrame.LocalsBase;
                            sp = curFrame.Sp;
                            pc = curFrame.Pc;
                            continue dispatch;
                        }

                        if (calleeObj is Builtin { FastHandler: { } fast } &&
                            fast(interp, ctx, stack.AsSpan(calleePos + 1, argc), out var fastRes))
                        {
                            sp = calleePos;
                            stack[sp++] = fastRes;
                            break;
                        }

                        var calleeFull = calleeVal.ToObject();
                        // Builtin, host callable, or tree-walker StarFunction.
                        if (calleeFull is not ICallable callable)
                        {
                            throw new StarlarkException($"Operation `call()` not supported on type '{Types.Name(calleeFull)}': not callable");
                        }
                        var argObjs = argc == 0 ? [] : new object?[argc];
                        for (int i = 0; i < argc; i++) argObjs[i] = stack[calleePos + 1 + i].ToObject();
                        sp = calleePos;

                        // Flush steps and spill frame before calling into native code (Futures / ScriptThread / Interop).
                        curFrame.Pc = pc;
                        curFrame.Sp = sp;
                        ctx.Steps += stepBatch - stepBatchLeft;
                        stepBatch = 0;
                        stepBatchLeft = 0;

                        if (calleeFull is Builtin { VmHandler: { } vmHandler })
                        {
                            var outcome = vmHandler(interp, ctx, allowAsync, argObjs, EmptyKwargs);
                            stepBatch = maxSteps > 0 ? (int)Math.Min(1024L, Math.Max(0L, maxSteps - ctx.Steps)) : 1024;
                            stepBatchLeft = stepBatch;
                            if (!ApplyBuiltinOutcome(interp, ctx, state, outcome, allowAsync, out suspendedRequest))
                            {
                                suspended = true;
                                break dispatch;
                            }
                            // Reload registers in case a continuation pushed a Starlark frame or resized stack.
                            frameIdx = state.FrameCount - 1;
                            curFrame = ref state.Frames[frameIdx];
                            codeObj = curFrame.Code;
                            code = codeObj.Code;
                            consts = codeObj.Constants;
                            globals = curFrame.ModuleGlobals;
                            cells = curFrame.Cells;
                            freeVars = curFrame.FreeVars;
                            stack = state.Stack;
                            localsBase = curFrame.LocalsBase;
                            sp = curFrame.Sp;
                            pc = curFrame.Pc;
                            continue dispatch;
                        }

                        var res = callable.Call(interp, argObjs, EmptyKwargs);
                        stepBatch = maxSteps > 0 ? (int)Math.Min(1024L, Math.Max(0L, maxSteps - ctx.Steps)) : 1024;
                        stepBatchLeft = stepBatch;
                        stack = state.Stack;
                        curFrame = ref state.Frames[frameIdx];
                        stack[sp++] = StarVal.FromObject(res);
                        break;
                    }

                    case Opcode.LoadMethod:
                    {
                        int nameIdx = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        int icSlot = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc + 4, 4));
                        pc += 8;
                        string name = (string)consts[nameIdx].Ref!;
                        var recvVal = stack[sp - 1];
                        var recvRef = recvVal.Ref;
                        if (recvVal.IsRef && recvRef is not null)
                        {
                            var ic = codeObj.AttrCaches[icSlot];
                            if (ic is { Method: { } cachedMethod } && recvRef.GetType() == ic.TargetType)
                            {
                                stack[sp - 1] = StarVal.FromRefTag(cachedMethod, nameIdx);
                                stack[sp++] = recvVal;
                                break;
                            }
                            if (Methods.TryGetMethod(recvRef, name, out var foundMethod))
                            {
                                codeObj.AttrCaches[icSlot] = new AttrIcEntry(recvRef.GetType(), null, -1, foundMethod);
                                stack[sp - 1] = StarVal.FromRefTag(foundMethod, nameIdx);
                                stack[sp++] = recvVal;
                                break;
                            }
                            if (recvRef is StarRecord rec)
                            {
                                if (ic is not null && ReferenceEquals(ic.RecordType, rec.Type))
                                {
                                    stack[sp - 1] = StarVal.FromRef(UnboundMethodSentinel);
                                    stack[sp++] = StarVal.FromObject(rec.Values[ic.FieldIndex]);
                                    break;
                                }
                                int fi = rec.Type.FindFieldIndex(name);
                                if (fi >= 0)
                                {
                                    codeObj.AttrCaches[icSlot] = new AttrIcEntry(null, rec.Type, fi, null);
                                    stack[sp - 1] = StarVal.FromRef(UnboundMethodSentinel);
                                    stack[sp++] = StarVal.FromObject(rec.Values[fi]);
                                    break;
                                }
                            }
                        }
                        var attrObj = Methods.GetAttr(recvVal.ToObject(), name);
                        stack[sp - 1] = StarVal.FromRef(UnboundMethodSentinel);
                        stack[sp++] = StarVal.FromObject(attrObj);
                        break;
                    }

                    case Opcode.CallMethod:
                    {
                        int argc = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        int slotPos = sp - argc - 2;
                        var firstRef = stack[slotPos].Ref;

                        if (firstRef is Method method)
                        {
                            var receiver = stack[slotPos + 1].Ref!;
                            // Zero-alloc, zero-box hot paths for list.append(x) and dict.get(k[, d]).
                            if (ReferenceEquals(method, ListAppendMethod) && argc == 1)
                            {
                                ((StarList)receiver).AddVal(stack[slotPos + 2]);
                                sp = slotPos;
                                stack[sp++] = StarVal.None;
                                break;
                            }
                            if (ReferenceEquals(method, DictGetMethod) && (argc == 1 || argc == 2))
                            {
                                var dict = (StarDict)receiver;
                                var keyObj = stack[slotPos + 2].ToObject();
                                var outVal = dict.TryGet(keyObj, out var found)
                                    ? StarVal.FromObject(found)
                                    : (argc == 2 ? stack[slotPos + 3] : StarVal.None);
                                sp = slotPos;
                                stack[sp++] = outVal;
                                break;
                            }

                            string methodName = (string)consts[(int)stack[slotPos].Bits].Ref!;
                            var mArgs = argc == 0 ? [] : new object?[argc];
                            for (int i = 0; i < argc; i++) mArgs[i] = stack[slotPos + 2 + i].ToObject();
                            sp = slotPos;

                            curFrame.Pc = pc;
                            curFrame.Sp = sp;
                            ctx.Steps += stepBatch - stepBatchLeft;
                            stepBatch = 0;
                            stepBatchLeft = 0;

                            var reader = new ArgReader(methodName, mArgs, EmptyKwargs);
                            if (receiver is StarUtf16 or string) reader = reader.Mapped(Utf16.Unwrap);
                            var mRes = method(interp, receiver, reader);
                            reader.Done();

                            stepBatch = maxSteps > 0 ? (int)Math.Min(1024L, Math.Max(0L, maxSteps - ctx.Steps)) : 1024;
                            stepBatchLeft = stepBatch;
                            stack = state.Stack;
                            curFrame = ref state.Frames[frameIdx];
                            stack[sp++] = StarVal.FromObject(mRes);
                            break;
                        }

                        // Unbound attribute call (module function, struct/record field, host callable, BoundMethod).
                        var calleeVal = stack[slotPos + 1];
                        var calleeObj = calleeVal.Ref;
                        if (calleeObj is StarFunction sf && sf.Code is not null)
                        {
                            if (jitCompiler is not null && !hasHooks && TryInvokeJit(jitCompiler, ctx, sf, stack, slotPos + 2, argc, ref stepBatch, ref stepBatchLeft, maxSteps, out var jitRes))
                            {
                                sp = slotPos;
                                stack[sp++] = jitRes;
                                break;
                            }
                            if (profiler is not null) profiler.RecordCall(sf.Code);
                            curFrame.Pc = pc;
                            curFrame.Sp = slotPos;
                            PushFunctionFramePositional(interp, ctx, state, sf, slotPos + 2, argc, sp);
                            frameIdx = state.FrameCount - 1;
                            curFrame = ref state.Frames[frameIdx];
                            codeObj = curFrame.Code;
                            code = codeObj.Code;
                            consts = codeObj.Constants;
                            globals = curFrame.ModuleGlobals;
                            cells = curFrame.Cells;
                            freeVars = curFrame.FreeVars;
                            stack = state.Stack;
                            localsBase = curFrame.LocalsBase;
                            sp = curFrame.Sp;
                            pc = curFrame.Pc;
                            continue dispatch;
                        }

                        if (calleeObj is Builtin { FastHandler: { } fast } &&
                            fast(interp, ctx, stack.AsSpan(slotPos + 2, argc), out var fastRes))
                        {
                            sp = slotPos;
                            stack[sp++] = fastRes;
                            break;
                        }

                        var calleeFull = calleeVal.ToObject();
                        if (calleeFull is not ICallable callable)
                        {
                            throw new StarlarkException($"Operation `call()` not supported on type '{Types.Name(calleeFull)}': not callable");
                        }
                        var argObjs = argc == 0 ? [] : new object?[argc];
                        for (int i = 0; i < argc; i++) argObjs[i] = stack[slotPos + 2 + i].ToObject();
                        sp = slotPos;

                        curFrame.Pc = pc;
                        curFrame.Sp = sp;
                        ctx.Steps += stepBatch - stepBatchLeft;
                        stepBatch = 0;
                        stepBatchLeft = 0;

                        if (calleeFull is Builtin { VmHandler: { } vmHandler })
                        {
                            var outcome = vmHandler(interp, ctx, allowAsync, argObjs, EmptyKwargs);
                            stepBatch = maxSteps > 0 ? (int)Math.Min(1024L, Math.Max(0L, maxSteps - ctx.Steps)) : 1024;
                            stepBatchLeft = stepBatch;
                            if (!ApplyBuiltinOutcome(interp, ctx, state, outcome, allowAsync, out suspendedRequest))
                            {
                                suspended = true;
                                break dispatch;
                            }
                            frameIdx = state.FrameCount - 1;
                            curFrame = ref state.Frames[frameIdx];
                            codeObj = curFrame.Code;
                            code = codeObj.Code;
                            consts = codeObj.Constants;
                            globals = curFrame.ModuleGlobals;
                            cells = curFrame.Cells;
                            freeVars = curFrame.FreeVars;
                            stack = state.Stack;
                            localsBase = curFrame.LocalsBase;
                            sp = curFrame.Sp;
                            pc = curFrame.Pc;
                            continue dispatch;
                        }

                        var res = callable.Call(interp, argObjs, EmptyKwargs);
                        stepBatch = maxSteps > 0 ? (int)Math.Min(1024L, Math.Max(0L, maxSteps - ctx.Steps)) : 1024;
                        stepBatchLeft = stepBatch;
                        stack = state.Stack;
                        curFrame = ref state.Frames[frameIdx];
                        stack[sp++] = StarVal.FromObject(res);
                        break;
                    }

                    case Opcode.CallKw:
                    {
                        int posCount = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        int kwNamesIdx = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc + 4, 4));
                        pc += 8;
                        var kwNames = (string[])consts[kwNamesIdx].Ref!;
                        int totalArgs = posCount + kwNames.Length;
                        int calleePos = sp - totalArgs - 1;
                        var calleeObj = stack[calleePos].ToObject();
                        if (calleeObj is not ICallable callable)
                        {
                            throw new StarlarkException($"Operation `call()` not supported on type '{Types.Name(calleeObj)}': not callable");
                        }

                        var posArgs = posCount == 0 ? [] : new object?[posCount];
                        for (int i = 0; i < posCount; i++) posArgs[i] = stack[calleePos + 1 + i].ToObject();
                        var kwargs = new KeyValuePair<string, object?>[kwNames.Length];
                        for (int i = 0; i < kwNames.Length; i++)
                        {
                            kwargs[i] = new KeyValuePair<string, object?>(kwNames[i], stack[calleePos + 1 + posCount + i].ToObject());
                        }
                        sp = calleePos;

                        curFrame.Pc = pc;
                        curFrame.Sp = sp;
                        if (calleeObj is StarFunction sf && sf.Code is not null)
                        {
                            PushFunctionFrame(interp, ctx, state, sf, posArgs, kwargs, sp, isContinuation: false);
                            frameIdx = state.FrameCount - 1;
                            curFrame = ref state.Frames[frameIdx];
                            codeObj = curFrame.Code;
                            code = codeObj.Code;
                            consts = codeObj.Constants;
                            globals = curFrame.ModuleGlobals;
                            cells = curFrame.Cells;
                            freeVars = curFrame.FreeVars;
                            stack = state.Stack;
                            localsBase = curFrame.LocalsBase;
                            sp = curFrame.Sp;
                            pc = curFrame.Pc;
                            continue dispatch;
                        }

                        ctx.Steps += stepBatch - stepBatchLeft;
                        stepBatch = 0;
                        stepBatchLeft = 0;
                        if (calleeObj is Builtin { VmHandler: { } vmHandler })
                        {
                            var outcome = vmHandler(interp, ctx, allowAsync, posArgs, kwargs);
                            stepBatch = maxSteps > 0 ? (int)Math.Min(1024L, Math.Max(0L, maxSteps - ctx.Steps)) : 1024;
                            stepBatchLeft = stepBatch;
                            if (!ApplyBuiltinOutcome(interp, ctx, state, outcome, allowAsync, out suspendedRequest))
                            {
                                suspended = true;
                                break dispatch;
                            }
                            frameIdx = state.FrameCount - 1;
                            curFrame = ref state.Frames[frameIdx];
                            codeObj = curFrame.Code;
                            code = codeObj.Code;
                            consts = codeObj.Constants;
                            globals = curFrame.ModuleGlobals;
                            cells = curFrame.Cells;
                            freeVars = curFrame.FreeVars;
                            stack = state.Stack;
                            localsBase = curFrame.LocalsBase;
                            sp = curFrame.Sp;
                            pc = curFrame.Pc;
                            continue dispatch;
                        }

                        var res = callable.Call(interp, posArgs, kwargs);
                        stepBatch = maxSteps > 0 ? (int)Math.Min(1024L, Math.Max(0L, maxSteps - ctx.Steps)) : 1024;
                        stepBatchLeft = stepBatch;
                        stack = state.Stack;
                        curFrame = ref state.Frames[frameIdx];
                        stack[sp++] = StarVal.FromObject(res);
                        break;
                    }

                    case Opcode.CallStar:
                    {
                        int specIdx = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        var spec = (CallStarSpec)consts[specIdx].Ref!;
                        int n = spec.Kinds.Length;
                        int calleePos = sp - n - 1;
                        var calleeObj = stack[calleePos].ToObject();

                        var posList = new List<object?>(n);
                        List<KeyValuePair<string, object?>>? kwList = null;
                        for (int i = 0; i < n; i++)
                        {
                            var v = stack[calleePos + 1 + i].ToObject();
                            switch (spec.Kinds[i])
                            {
                                case CallArgKind.Positional:
                                    posList.Add(v);
                                    break;
                                case CallArgKind.Named:
                                    (kwList ??= []).Add(new(spec.Names[i]!, v));
                                    break;
                                case CallArgKind.Star:
                                    posList.AddRange(Ops.Materialize(v));
                                    break;
                                case CallArgKind.StarStar:
                                    if (v is not StarDict d) throw new StarlarkException("Argument after ** must be a dictionary");
                                    foreach (var kv in d.Entries)
                                    {
                                        if (kv.Key is not string key) throw new StarlarkException("Dictionary keys passed with ** must be strings");
                                        (kwList ??= []).Add(new(key, kv.Value));
                                    }
                                    break;
                            }
                        }

                        if (calleeObj is not ICallable callable)
                        {
                            throw new StarlarkException($"Operation `call()` not supported on type '{Types.Name(calleeObj)}': not callable");
                        }
                        sp = calleePos;
                        IReadOnlyList<KeyValuePair<string, object?>> kwargs = kwList ?? (IReadOnlyList<KeyValuePair<string, object?>>)EmptyKwargs;

                        curFrame.Pc = pc;
                        curFrame.Sp = sp;
                        if (calleeObj is StarFunction sf && sf.Code is not null)
                        {
                            PushFunctionFrame(interp, ctx, state, sf, posList, kwargs, sp, isContinuation: false);
                            frameIdx = state.FrameCount - 1;
                            curFrame = ref state.Frames[frameIdx];
                            codeObj = curFrame.Code;
                            code = codeObj.Code;
                            consts = codeObj.Constants;
                            globals = curFrame.ModuleGlobals;
                            cells = curFrame.Cells;
                            freeVars = curFrame.FreeVars;
                            stack = state.Stack;
                            localsBase = curFrame.LocalsBase;
                            sp = curFrame.Sp;
                            pc = curFrame.Pc;
                            continue dispatch;
                        }

                        ctx.Steps += stepBatch - stepBatchLeft;
                        stepBatch = 0;
                        stepBatchLeft = 0;
                        if (calleeObj is Builtin { VmHandler: { } vmHandler })
                        {
                            var outcome = vmHandler(interp, ctx, allowAsync, posList, kwargs);
                            stepBatch = maxSteps > 0 ? (int)Math.Min(1024L, Math.Max(0L, maxSteps - ctx.Steps)) : 1024;
                            stepBatchLeft = stepBatch;
                            if (!ApplyBuiltinOutcome(interp, ctx, state, outcome, allowAsync, out suspendedRequest))
                            {
                                suspended = true;
                                break dispatch;
                            }
                            frameIdx = state.FrameCount - 1;
                            curFrame = ref state.Frames[frameIdx];
                            codeObj = curFrame.Code;
                            code = codeObj.Code;
                            consts = codeObj.Constants;
                            globals = curFrame.ModuleGlobals;
                            cells = curFrame.Cells;
                            freeVars = curFrame.FreeVars;
                            stack = state.Stack;
                            localsBase = curFrame.LocalsBase;
                            sp = curFrame.Sp;
                            pc = curFrame.Pc;
                            continue dispatch;
                        }

                        var res = callable.Call(interp, posList, kwargs);
                        stepBatch = maxSteps > 0 ? (int)Math.Min(1024L, Math.Max(0L, maxSteps - ctx.Steps)) : 1024;
                        stepBatchLeft = stepBatch;
                        stack = state.Stack;
                        curFrame = ref state.Frames[frameIdx];
                        stack[sp++] = StarVal.FromObject(res);
                        break;
                    }

                    case Opcode.Load:
                    {
                        int specIdx = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(pc, 4));
                        pc += 4;
                        var spec = (LoadSpec)consts[specIdx].Ref!;
                        if (ctx.IsTask) throw new StarlarkException("`load` cannot run inside a task");

                        if (interp.TryGetCachedModule(spec.ModuleId, out var cached))
                        {
                            if (cached is null)
                            {
                                throw new StarlarkException($"Cycle in load graph: module `{spec.ModuleId}` is being loaded");
                            }
                            ApplyLoadBindings(spec, cached, globals, stack, localsBase, cells);
                            break;
                        }

                        // Heap-frame module load: zero C# recursion even for deep load() chains.
                        ctx.Steps += stepBatch - stepBatchLeft;
                        stepBatch = 0;
                        stepBatchLeft = 0;
                        curFrame.Pc = pc;
                        curFrame.Sp = sp;

                        if (allowAsync && interp.AsyncSourceLoader is { } asyncLoader && interp.CompiledModuleLoader?.Invoke(spec.ModuleId) is null)
                        {
                            var loadSp = sp;
                            var loadTask = asyncLoader(spec.ModuleId, ctx.Token).AsTask();
                            if (!loadTask.IsCompleted)
                            {
                                suspendedRequest = new AwaitTaskRequest(loadTask, () =>
                                {
                                    string? src = loadTask.GetAwaiter().GetResult()
                                        ?? interp.SourceLoader?.Invoke(spec.ModuleId)
                                        ?? StandardLibrary.Read(spec.ModuleId);
                                    if (src is null) throw new StarlarkException($"Cannot load module `{spec.ModuleId}`");
                                    var asyncModCode = interp.BeginVmLoadFromSource(spec.ModuleId, src, ctx, out int sDepth, out object[] sActive);
                                    var asyncModGlobals = new StarVal[asyncModCode.GlobalNames.Length];
                                    PushModuleFrame(ctx, state, asyncModCode, asyncModGlobals, loadSp, isLoad: true,
                                        loadId: spec.ModuleId, loadSpec: spec, savedDepth: sDepth, savedActive: sActive);
                                    return new ValueResult(StarVal.None, SkipPush: true);
                                });
                                suspended = true;
                                break dispatch;
                            }
                            string? syncSrc = loadTask.GetAwaiter().GetResult()
                                ?? interp.SourceLoader?.Invoke(spec.ModuleId)
                                ?? StandardLibrary.Read(spec.ModuleId)
                                ?? throw new StarlarkException($"Cannot load module `{spec.ModuleId}`");
                            var syncModCode = interp.BeginVmLoadFromSource(spec.ModuleId, syncSrc, ctx, out int syncDepth, out object[] syncActive);
                            var syncModGlobals = new StarVal[syncModCode.GlobalNames.Length];
                            PushModuleFrame(ctx, state, syncModCode, syncModGlobals, sp, isLoad: true,
                                loadId: spec.ModuleId, loadSpec: spec, savedDepth: syncDepth, savedActive: syncActive);
                        }
                        else
                        {
                            var modCode = interp.BeginVmLoad(spec.ModuleId, ctx, out int savedDepth, out object[] savedActive);
                            var modGlobals = new StarVal[modCode.GlobalNames.Length];
                            PushModuleFrame(ctx, state, modCode, modGlobals, sp, isLoad: true,
                                loadId: spec.ModuleId, loadSpec: spec, savedDepth: savedDepth, savedActive: savedActive);
                        }
                        stepBatch = maxSteps > 0 ? (int)Math.Min(1024L, Math.Max(0L, maxSteps - ctx.Steps)) : 1024;
                        stepBatchLeft = stepBatch;

                        frameIdx = state.FrameCount - 1;
                        curFrame = ref state.Frames[frameIdx];
                        codeObj = curFrame.Code;
                        code = codeObj.Code;
                        consts = codeObj.Constants;
                        globals = curFrame.ModuleGlobals;
                        cells = curFrame.Cells;
                        freeVars = curFrame.FreeVars;
                        stack = state.Stack;
                        localsBase = curFrame.LocalsBase;
                        sp = curFrame.Sp;
                        pc = curFrame.Pc;
                        continue dispatch;
                    }

                    case Opcode.Return:
                    {
                        var ret = stack[--sp];
                        // Close any active iterators owned by this frame.
                        state.CloseIteratorsDownTo(curFrame.IterBase);

                        if (curFrame.Function is { } retFn)
                        {
                            if (retFn.ReturnType is { } rt)
                            {
                                var retObj = ret.ToObject();
                                if (!rt.Matches(retObj)) Annotations.Check(rt, retObj, "return type");
                            }
                            if (!ctx.IsTask) Futures.FutureBuiltins.CheckCallCollected(ctx, curFrame.SpawnedBefore);
                            ctx.Depth--;
                            if (curFrame.TrackedDecl is { } td) ctx.Active.Remove(td);
                        }

                        bool wasLoad = curFrame.IsLoadFrame;
                        bool wasCont = curFrame.IsContinuationCall;
                        string? loadId = curFrame.LoadModuleId;
                        LoadSpec? pendingLoad = curFrame.PendingLoadSpec;
                        int savedDepth = curFrame.SavedDepth;
                        object[]? savedActive = curFrame.SavedActive;
                        var finishedGlobals = globals;
                        var finishedCode = codeObj;

                        // Clear local + stack slots for GC hygiene and pop the frame.
                        Array.Clear(stack, curFrame.LocalsBase, sp - curFrame.LocalsBase);
                        state.Frames[--state.FrameCount] = default;

                        if (wasLoad)
                        {
                            var loadedMod = FreezeModuleGlobals(finishedCode, finishedGlobals);
                            interp.FinishVmLoad(loadId!, loadedMod, ctx, savedDepth, savedActive!);
                            frameIdx = state.FrameCount - 1;
                            curFrame = ref state.Frames[frameIdx];
                            codeObj = curFrame.Code;
                            code = codeObj.Code;
                            consts = codeObj.Constants;
                            globals = curFrame.ModuleGlobals;
                            cells = curFrame.Cells;
                            freeVars = curFrame.FreeVars;
                            stack = state.Stack;
                            localsBase = curFrame.LocalsBase;
                            sp = curFrame.Sp;
                            pc = curFrame.Pc;
                            ApplyLoadBindings(pendingLoad!, loadedMod, globals, stack, localsBase, cells);
                            continue dispatch;
                        }

                        if (wasCont)
                        {
                            var cont = state.Continuations.Pop();
                            ctx.Steps += stepBatch - stepBatchLeft;
                            stepBatch = 0;
                            stepBatchLeft = 0;
                            var outcome = cont.Resume(ret);
                            stepBatch = maxSteps > 0 ? (int)Math.Min(1024L, Math.Max(0L, maxSteps - ctx.Steps)) : 1024;
                            stepBatchLeft = stepBatch;
                            if (!ApplyBuiltinOutcome(interp, ctx, state, outcome, allowAsync, out suspendedRequest))
                            {
                                suspended = true;
                                break dispatch;
                            }
                            frameIdx = state.FrameCount - 1;
                            curFrame = ref state.Frames[frameIdx];
                            codeObj = curFrame.Code;
                            code = codeObj.Code;
                            consts = codeObj.Constants;
                            globals = curFrame.ModuleGlobals;
                            cells = curFrame.Cells;
                            freeVars = curFrame.FreeVars;
                            stack = state.Stack;
                            localsBase = curFrame.LocalsBase;
                            sp = curFrame.Sp;
                            pc = curFrame.Pc;
                            continue dispatch;
                        }

                        if (state.FrameCount == baseDepth)
                        {
                            returnValue = ret;
                            break dispatch;
                        }

                        // Return into caller VM frame.
                        frameIdx = state.FrameCount - 1;
                        curFrame = ref state.Frames[frameIdx];
                        codeObj = curFrame.Code;
                        code = codeObj.Code;
                        consts = codeObj.Constants;
                        globals = curFrame.ModuleGlobals;
                        cells = curFrame.Cells;
                        freeVars = curFrame.FreeVars;
                        stack = state.Stack;
                        localsBase = curFrame.LocalsBase;
                        sp = curFrame.Sp;
                        pc = curFrame.Pc;
                        stack[sp++] = ret;
                        break;
                    }
                }
            }
        }
        catch (StarlarkException e)
        {
            if (state.FrameCount > baseDepth)
            {
                state.Frames[state.FrameCount - 1].Pc = pc;
                state.Frames[state.FrameCount - 1].Sp = sp;
            }
            ctx.Steps += stepBatch - stepBatchLeft;
            stepBatch = 0;
            stepBatchLeft = 0;
            UnwindFrames(interp, ctx, state, baseDepth, e);
            throw;
        }
        finally
        {
            ctx.Steps += stepBatch - stepBatchLeft;
            stepBatch = 0;
            stepBatchLeft = 0;
            if (!suspended && state.FrameCount > baseDepth)
            {
                state.Frames[state.FrameCount - 1].Pc = pc;
                state.Frames[state.FrameCount - 1].Sp = sp;
                UnwindFrames(interp, ctx, state, baseDepth, null);
            }
        }

        return returnValue;
    }

    /// <summary>
    /// Applies a C# 15 <see cref="BuiltinOutcome"/> union: pushes a value, pushes a heap-stack callback frame,
    /// or suspends the VM for async <c>await</c>. Returns false when suspended.
    /// </summary>
    private static bool ApplyBuiltinOutcome(Interpreter interp, ExecutionContext ctx, VmState state,
        BuiltinOutcome outcome, bool allowAsync, out AwaitTaskRequest? suspendedRequest)
    {
        suspendedRequest = null;
        while (true)
        {
            switch (outcome)
            {
                case ValueResult vr:
                {
                    if (!vr.SkipPush)
                    {
                        ref var top = ref state.Frames[state.FrameCount - 1];
                        state.EnsureStack(top.Sp + 1);
                        state.Stack[top.Sp++] = vr.Value;
                    }
                    return true;
                }
                case CallScriptRequest req:
                {
                    int callerDepth = state.FrameCount;
                    int callerSp = state.Frames[callerDepth - 1].Sp;
                    if (req.Callee.Code is not null)
                    {
                        state.Continuations.Push(new VmContinuation(callerDepth, req.Resume));
                        var argObjs = new object?[req.Args.Length];
                        for (int i = 0; i < req.Args.Length; i++) argObjs[i] = req.Args[i].ToObject();
                        PushFunctionFrame(interp, ctx, state, req.Callee, argObjs, EmptyKwargs, callerSp, isContinuation: true);
                        return true;
                    }
                    // Fallback if callback is a tree-walker StarFunction.
                    var objs = new object?[req.Args.Length];
                    for (int i = 0; i < req.Args.Length; i++) objs[i] = req.Args[i].ToObject();
                    var res = interp.CallFunction(req.Callee, objs, EmptyKwargs);
                    outcome = req.Resume(StarVal.FromObject(res));
                    continue;
                }
                case AwaitTaskRequest aw:
                {
                    if (allowAsync && !aw.Pending.IsCompleted)
                    {
                        suspendedRequest = aw;
                        return false;
                    }
                    if (!aw.Pending.IsCompleted)
                    {
                        if (!ExecutionContext.WaitUntilDeadline(aw.Pending, ctx.DeadlineTicks, ctx.Token))
                        {
                            throw new ExecutionLimitException("time", $"Script exceeded the time limit of {interp.Timeout}");
                        }
                    }
                    outcome = aw.Resume();
                    continue;
                }
            }
        }
    }

    private static void UnwindFrames(Interpreter interp, ExecutionContext ctx, VmState state, int baseDepth, StarlarkException? error)
    {
        while (state.FrameCount > baseDepth)
        {
            ref var f = ref state.Frames[state.FrameCount - 1];
            state.CloseIteratorsDownTo(f.IterBase);

            if (error is not null)
            {
                if (f.Code.SpanForPc(Math.Max(0, f.Pc - 1)) is { } span)
                {
                    error.AttachLocation(span, f.Code.CodeMap);
                }
                if (!f.Code.IsModule)
                {
                    error.LeaveFrame(f.Code.Name);
                }
            }

            if (f.Function is not null)
            {
                ctx.Depth--;
                if (f.TrackedDecl is { } td) ctx.Active.Remove(td);
            }
            if (f.IsLoadFrame)
            {
                interp.AbortVmLoad(f.LoadModuleId!, ctx, f.SavedDepth, f.SavedActive!);
            }
            if (f.IsContinuationCall && state.Continuations.Count > 0)
            {
                state.Continuations.Pop();
            }

            int clearLen = Math.Max(0, f.Sp - f.LocalsBase);
            if (clearLen > 0) Array.Clear(state.Stack, f.LocalsBase, clearLen);
            state.Frames[--state.FrameCount] = default;
        }
    }

    private static void ApplyLoadBindings(LoadSpec spec, Module module, StarVal[] globals, StarVal[] stack, int localsBase, VmCell[]? cells)
    {
        foreach (var (their, slot, isGlobal, isCell) in spec.Bindings)
        {
            if (their.StartsWith('_') || !module.TryGet(their, out var v))
            {
                throw new StarlarkException($"Module `{spec.ModuleId}` does not export `{their}`");
            }
            var sv = StarVal.FromObject(v);
            if (isGlobal) globals[slot] = sv;
            else if (isCell) cells![slot].Value = sv;
            else stack[localsBase + slot] = sv;
        }
    }

    private static StarVal ExecInPlace(AssignOp op, StarVal oldVal, StarVal rhsVal)
    {
        switch (op)
        {
            case AssignOp.Add when oldVal.Ref is StarList list:
                list.AddRange(Ops.Materialize(rhsVal.ToObject()));
                return oldVal;
            case AssignOp.BitOr when oldVal.Ref is StarDict d && rhsVal.Ref is StarDict otherD:
                foreach (var kv in otherD.Entries.ToList()) d.Set(kv.Key, kv.Value);
                return oldVal;
            case AssignOp.BitOr when oldVal.Ref is StarSet s && rhsVal.Ref is StarSet otherS:
                foreach (var x in otherS.Items.ToList()) s.Add(x);
                return oldVal;
            case AssignOp.BitAnd when oldVal.Ref is StarSet s && rhsVal.Ref is StarSet otherS:
                foreach (var x in s.Items.ToList()) if (!otherS.Contains(x)) s.Remove(x);
                return oldVal;
            case AssignOp.Subtract when oldVal.Ref is StarSet s && rhsVal.Ref is StarSet otherS:
                foreach (var x in otherS.Items.ToList()) s.Remove(x);
                return oldVal;
            case AssignOp.BitXor when oldVal.Ref is StarSet s && rhsVal.Ref is StarSet otherS:
                foreach (var x in otherS.Items.ToList()) { if (s.Contains(x)) s.Remove(x); else s.Add(x); }
                return oldVal;
        }
        return op switch
        {
            AssignOp.Add => StarVal.Add(oldVal, rhsVal),
            AssignOp.Subtract => StarVal.Sub(oldVal, rhsVal),
            AssignOp.Multiply => StarVal.Mul(oldVal, rhsVal),
            AssignOp.Divide => StarVal.Div(oldVal, rhsVal),
            AssignOp.FloorDivide => StarVal.FloorDiv(oldVal, rhsVal),
            AssignOp.Percent => StarVal.Mod(oldVal, rhsVal),
            AssignOp.BitAnd => StarVal.BitAnd(oldVal, rhsVal),
            AssignOp.BitOr => StarVal.BitOr(oldVal, rhsVal),
            AssignOp.BitXor => StarVal.BitXor(oldVal, rhsVal),
            AssignOp.LeftShift => StarVal.Shl(oldVal, rhsVal),
            AssignOp.RightShift => StarVal.Shr(oldVal, rhsVal),
            _ => throw new ArgumentOutOfRangeException(nameof(op)),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryInvokeJit(IVmJitCompiler jit, ExecutionContext ctx, StarFunction sf,
        StarVal[] stack, int argStart, int argc, ref int stepBatch, ref int stepBatchLeft, long maxSteps, out StarVal result)
    {
        var code = sf.Code!;
        var entry = code.JitEntry;
        if (entry is null)
        {
            if (code.JitAttempted || sf.ParamTypes is not null || sf.ReturnType is not null || code.CellCount > 0)
            {
                result = default;
                return false;
            }
            if (Interlocked.Increment(ref code.CallCount) < jit.HotThreshold)
            {
                result = default;
                return false;
            }
            code.JitAttempted = true;
            entry = jit.TryCompile(code);
            code.JitEntry = entry;
            if (entry is null)
            {
                result = default;
                return false;
            }
        }
        // Invoke leaf JIT for positional calls (including defaulted parameters and captured closures).
        if (code.Params is not { } parms || parms.Indices.Args is not null || parms.Indices.Kwargs is not null
            || parms.Params.Count != parms.Indices.NumPositional || argc > parms.Indices.NumPositional)
        {
            result = default;
            return false;
        }
        ctx.Steps += stepBatch - stepBatchLeft;
        stepBatch = 0;
        stepBatchLeft = 0;
        bool ok = entry(ctx, stack, argStart, argc, sf.ModuleGlobals!, sf.ValDefaults, sf.FreeVars, out result);
        stepBatch = maxSteps > 0 ? (int)Math.Min(1024L, Math.Max(0L, maxSteps - ctx.Steps)) : 1024;
        stepBatchLeft = stepBatch;
        return ok;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunDebugAndProfileHook(ExecutionContext ctx, VmState state, CodeObject codeObj, int pc,
        IVmDebugger? debugger, VmProfiler? profiler, ref CodeObject? lastDebugCode, ref int lastDebugLine, int pendingSteps)
    {
        if (profiler is not null)
        {
            profiler.RecordStep(state, codeObj);
        }
        if (debugger is null) return;
        if (codeObj.SpanForPc(pc) is not { } span) return;
        var resolved = codeObj.CodeMap.ResolveSpan(span).Begin;
        int line = resolved.Line + 1;
        if (ReferenceEquals(lastDebugCode, codeObj) && line == lastDebugLine) return;
        lastDebugCode = codeObj;
        lastDebugLine = line;
        string fileName = codeObj.CodeMap.FileName;
        int depth = state.FrameCount;
        if (!debugger.ShouldBreak(fileName, line, depth)) return;

        var frames = new VmDebugFrame[depth];
        for (int i = 0; i < depth; i++)
        {
            ref var f = ref state.Frames[i];
            var fSpan = f.Code.SpanForPc(Math.Max(0, f.Pc - (i == depth - 1 ? 0 : 1)));
            int fLine = 0, fCol = 0;
            if (fSpan is { } fs)
            {
                var pos = f.Code.CodeMap.ResolveSpan(fs).Begin;
                fLine = pos.Line + 1;
                fCol = pos.Column + 1;
            }
            var locals = new Dictionary<string, object?>(f.Code.LocalCount + f.Code.CellCount, StringComparer.Ordinal);
            for (int l = 0; l < f.Code.LocalCount; l++)
            {
                var sv = state.Stack[f.LocalsBase + l];
                if (!sv.IsUnassigned) locals[f.Code.LocalNames[l]] = sv.ToObject();
            }
            if (f.Cells is not null)
            {
                for (int c = 0; c < f.Cells.Length; c++)
                {
                    var sv = f.Cells[c].Value;
                    if (!sv.IsUnassigned) locals[f.Code.CellNames[c]] = sv.ToObject();
                }
            }
            frames[i] = new VmDebugFrame(f.Code.Name, f.Code.CodeMap.FileName, fLine, fCol, locals);
        }
        var dbgCtx = new VmDebugContext(fileName, line, resolved.Column + 1, codeObj.Name, depth, ctx.Steps + pendingSteps, frames);
        debugger.OnBreak(dbgCtx);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static StarlarkException UnassignedLocal(string name) =>
        new($"Local variable `{name}` referenced before assignment");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static StarlarkException UnassignedGlobal(string name) =>
        new($"Global variable `{name}` referenced before assignment");
}
