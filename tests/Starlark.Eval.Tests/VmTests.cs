using System.Collections.Concurrent;
using System.Numerics;
using System.Text;
using Starlark.Eval;
using Starlark.Eval.Futures;
using Starlark.Syntax;

namespace Starlark.Eval.Tests;

/// <summary>
/// Tests for the heap-frame bytecode VM: deep recursion and deep <c>load()</c> chains on 1 MB threads,
/// heap-frame builtin continuations, futures integration, cooperative <c>ExecuteAsync</c> suspension,
/// disassembly, and dual-engine parity with the tree walker.
/// </summary>
public class VmTests
{
    private static Interpreter Vm(Action<Interpreter>? configure = null)
    {
        var it = new Interpreter
        {
            Engine = Engine.Bytecode,
            Dialect = Dialect.Standard with
            {
                EnableTopLevelStmt = true,
                EnableTypes = DialectTypes.Enable,
                EnableFStrings = true,
            },
        };
        configure?.Invoke(it);
        return it;
    }

    private static Exception? RunOnSmallThread(Action action, int stackBytes = 1024 * 1024)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception e) { failure = e; }
        }, stackBytes) { IsBackground = true };
        thread.Start();
        thread.Join();
        return failure;
    }

    // ---------------------------------------------------------------- Goal 1: constant C# stack depth

    /// <summary>100,000 nested recursive Starlark calls succeed on an ordinary 1 MB thread without ScriptStackSize.</summary>
    [Fact]
    public void DeepRecursion100kOnOrdinary1MbThread()
    {
        const string code = """
            def count(n):
                if n == 0:
                    return 0
                return 1 + count(n - 1)
            r = count(99999)
            """;
        object? result = null;
        var err = RunOnSmallThread(() =>
        {
            var it = Vm(i =>
            {
                i.Dialect = i.Dialect with { EnableRecursion = true };
                i.MaxCallDepth = 100_000;
            });
            result = it.Execute("deep.star", code).Globals["r"];
        });
        Assert.Null(err);
        Assert.Equal(new BigInteger(99_999), result);
    }

    /// <summary>MaxCallDepth still terminates excessive recursion with the exact same error message.</summary>
    [Fact]
    public void DeepRecursionStillRespectsMaxCallDepth()
    {
        const string code = """
            def count(n):
                if n == 0:
                    return 0
                return count(n - 1)
            r = count(500)
            """;
        var it = Vm(i =>
        {
            i.Dialect = i.Dialect with { EnableRecursion = true };
            i.MaxCallDepth = 200;
        });
        var ex = Assert.Throws<StarlarkException>(() => it.Execute("cap.star", code));
        Assert.Contains("Starlark stack overflow: more than 200 nested calls", ex.RawMessage);
    }

    /// <summary>A deep load() chain runs on VM heap frames without recursing on the C# stack, and caps cleanly at MaxLoadDepth.</summary>
    [Fact]
    public void DeepLoadChainRunsOnHeapFrames()
    {
        object? result = null;
        var err = RunOnSmallThread(() =>
        {
            var it = Vm();
            it.SourceLoader = id =>
            {
                int n = int.Parse(id.Substring(1));
                return n == 0 ? "V = 1\n" : $"load('m{n - 1}', prev='V')\nV = prev + 1\n";
            };
            result = it.Execute("root.star", "load('m199', 'V')\nr = V\n").Globals["r"];
        });
        Assert.Null(err);
        Assert.Equal(new BigInteger(200), result);

        // One module past MaxLoadDepth ends in a clean StarlarkException.
        var it2 = Vm();
        it2.SourceLoader = id =>
        {
            int n = int.Parse(id.Substring(1));
            return n == 0 ? "V = 1\n" : $"load('m{n - 1}', prev='V')\nV = prev + 1\n";
        };
        var ex = Assert.Throws<StarlarkException>(() => it2.Execute("root.star", "load('m205', 'V')\n"));
        Assert.Contains("load() nesting exceeds", ex.RawMessage);
    }

    /// <summary>sorted(key=), min(key=), and max(key=) run Starlark key callbacks via heap-frame continuations.</summary>
    [Fact]
    public void SortedMinMaxKeyContinuationsStayOnHeap()
    {
        const string code = """
            def key_fn(n):
                if n <= 0:
                    return 0
                return 1 + key_fn(n - 1)

            xs = sorted([3000, 1000, 2000], key = key_fn)
            lo = min([3000, 1000, 2000], key = key_fn)
            hi = max([3000, 1000, 2000], key = key_fn)
            """;
        string? repr = null;
        var err = RunOnSmallThread(() =>
        {
            var it = Vm(i =>
            {
                i.Dialect = i.Dialect with { EnableRecursion = true };
                i.MaxCallDepth = 5000;
            });
            var mod = it.Execute("sort.star", code);
            repr = $"{Repr.Of(mod.Globals["xs"])}|{mod.Globals["lo"]}|{mod.Globals["hi"]}";
        });
        Assert.Null(err);
        Assert.Equal("[1000, 2000, 3000]|1000|3000", repr);
    }

    // ---------------------------------------------------------------- Disassembler & Compiler

    /// <summary>Disassembler prints locals, IncLocal specialization, and ReferencedGlobalSlots cleanly.</summary>
    [Fact]
    public void DisassemblerShowsSlotsAndReferencedGlobals()
    {
        const string src = """
            BASE = 10
            def add_loop(n):
                t = BASE
                for i in range(n):
                    t += 1
                return t
            """;
        var ast = AstModule.Parse("d.star", src, Dialect.Standard with { EnableTopLevelStmt = true });
        var code = Starlark.Eval.Vm.BytecodeCompiler.CompileModule(ast, name => name == "range", allowGlobalReassign: false);
        string text = Starlark.Eval.Vm.Disassembler.Disassemble(code);
        Assert.Contains("== add_loop", text);
        Assert.Contains("refGlobals: 0:BASE", text);
        Assert.Contains("IncLocal", text);
        Assert.Contains("ForRangePush", text);
    }

    // ---------------------------------------------------------------- Futures on VM & Cooperative Async Suspension

    /// <summary>Futures (threaded and inline) enforce transitive capture checks, snapshots, and deterministic steps on the VM.</summary>
    [Fact]
    public void FuturesIsolationAndDeterministicStepsOnVm()
    {
        const string src = """
            FACTOR = 3
            def work(x):
                t = 0
                for i in range(x):
                    t += i * FACTOR
                return t

            def run():
                f1 = spawn(work, 20)
                f2 = spawn(work, 30)
                xs = parallel_map(work, [5, 10, 15])
                return (all_of([f1, f2]), xs)

            r = run()
            """;

        var threaded = Vm(i =>
        {
            i.Dialect = i.Dialect with { EnableFutures = true };
            i.FutureLimits = new FutureLimits { RunInline = false };
        });
        var inline = Vm(i =>
        {
            i.Dialect = i.Dialect with { EnableFutures = true };
            i.FutureLimits = new FutureLimits { RunInline = true };
        });

        var rThreaded = threaded.Execute("f.star", src).Globals["r"];
        var rInline = inline.Execute("f.star", src).Globals["r"];
        Assert.Equal(Repr.Of(rThreaded), Repr.Of(rInline));
        Assert.Equal(threaded.LastRunSteps, inline.LastRunSteps);
    }

    /// <summary>Transitive closure capture through a nested def is rejected in O(1) by CodeObject.CapturesEnclosingLocal.</summary>
    [Fact]
    public void TransitiveClosureCaptureIsRejectedOnVm()
    {
        const string src = """
            def outer(x):
                def mid():
                    def leaf():
                        return x
                    return leaf()
                return spawn(mid).get()
            r = outer(7)
            """;
        var it = Vm(i => i.Dialect = i.Dialect with { EnableFutures = true });
        var ex = Assert.Throws<StarlarkException>(() => it.Execute("cap.star", src));
        Assert.Contains("captures variables of a function that is still running", ex.RawMessage);
    }

    /// <summary>
    /// ExecuteAsync cooperatively suspends the VM heap stack across future.get(), all_of(), parallel_map(),
    /// and async host functions — even on a single-threaded SynchronizationContext that would deadlock blocking Wait().
    /// </summary>
    [Fact]
    public async Task ExecuteAsyncSuspendsCooperativelyOnSingleThreadSyncContext()
    {
        // A single-threaded SynchronizationContext where continuations MUST run on the pump thread.
        // Any synchronous blocking Wait() on a task that yields back to this context would deadlock.
        var prev = SynchronizationContext.Current;
        var pump = new SingleThreadPump();
        try
        {
            var result = await pump.RunAsync(async () =>
            {
                var it = Vm(i => i.Dialect = i.Dialect with { EnableFutures = true });
                it.Register("fetch_async", async (string key) =>
                {
                    await Task.Delay(15); // resumes onto SingleThreadPump if not ConfigureAwait(false)
                    return key.ToUpperInvariant();
                }, threadSafe: true, asFuture: true);

                it.Register("fetch_direct", async (string key) =>
                {
                    await Task.Delay(15);
                    return "direct:" + key;
                }, threadSafe: true, asFuture: false);

                const string script = """
                    def worker(x):
                        return x * x

                    def main():
                        a = fetch_async("alpha")
                        b = fetch_async("beta")
                        c = fetch_direct("gamma")
                        f = spawn(worker, 9)
                        pm = parallel_map(worker, [1, 2, 3, 4])
                        return [all_of([a, b]), c, f.get(), pm]

                    r = main()
                    """;
                var mod = await it.ExecuteAsync("async.star", script);
                return Repr.Of(mod.Globals["r"]);
            });
            Assert.Equal("[[\"ALPHA\", \"BETA\"], \"direct:gamma\", 81, [1, 4, 9, 16]]", result);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prev);
        }
    }

    /// <summary>CallValueAsync suspends a VM-compiled Starlark function cleanly across async host tasks and preserves errors.</summary>
    [Fact]
    public async Task CallValueAsyncSuspendsAndPreservesErrors()
    {
        var it = Vm(i => i.Dialect = i.Dialect with { EnableFutures = true });
        it.Register("delay_val", async (int x) =>
        {
            await Task.Delay(10);
            return x + 100;
        }, threadSafe: true, asFuture: true);

        var mod = it.Execute("m.star", """
            def compute(x):
                f = delay_val(x)
                return f.get() * 2

            def broken(x):
                f = delay_val(x)
                v = f.get()
                fail("boom:" + str(v))

            def outer_broken(x):
                return broken(x)
            """);

        var ok = await it.CallValueAsync(mod.Globals["compute"], [new BigInteger(5)]);
        Assert.Equal(new BigInteger(210), ok);

        var ex = await Assert.ThrowsAsync<StarlarkException>(() => it.CallValueAsync(mod.Globals["outer_broken"], [new BigInteger(7)]));
        Assert.Contains("boom:107", ex.RawMessage);
        Assert.Contains("in broken", ex.MessageWithStack());
        Assert.Contains("in outer_broken", ex.MessageWithStack());
    }

    // ---------------------------------------------------------------- Dual-engine parity checks

    /// <summary>Iterator locks are released on break, return, and exception so containers remain mutable afterwards.</summary>
    [Fact]
    public void IteratorLocksUnwindOnBreakAndReturn()
    {
        const string code = """
            def early_return(xs):
                for x in xs:
                    if x == 2:
                        return x
                return -1

            def test():
                xs = [1, 2, 3]
                for x in xs:
                    if x == 2:
                        break
                xs.append(4)
                r = early_return(xs)
                xs.append(5)
                return (r, xs)

            out = test()
            """;
        AssertEnginesMatch(code, "out");
    }

    /// <summary>Comprehension closures inside a loop capture fresh cells per comprehension execution.</summary>
    [Fact]
    public void ComprehensionClosuresMatchTreeWalker()
    {
        const string code = """
            def make():
                groups = []
                for base in [10, 20]:
                    fns = [lambda: x + base for x in range(3)]
                    groups.append([f() for f in fns])
                return groups
            out = make()
            """;
        AssertEnginesMatch(code, "out");
    }

    /// <summary>In-place augmented assignments, runtime type annotations, and ScriptThread match the tree walker.</summary>
    [Fact]
    public void AnnotationsInPlaceOpsAndScriptThreadMatchTreeWalker()
    {
        const string code = """
            def helper(a: int, b: int = 5) -> int:
                x: int = a + b
                xs = [1, 2]
                xs += [x]
                d = {"a": 1}
                d |= {"b": xs[2]}
                s = set([1, 2, 3])
                s |= set([4])
                s &= set([2, 3, 4])
                s -= set([2])
                s ^= set([3, 9])
                return d["b"] + len(s) + depth_check()

            out = helper(10)
            """;

        string Run(Engine engine)
        {
            string stack = "";
            var it = new Interpreter
            {
                Engine = engine,
                Dialect = Dialect.Standard with { EnableTopLevelStmt = true, EnableTypes = DialectTypes.Enable },
            };
            it.Register("depth_check", (ScriptThread t) =>
            {
                stack = string.Join(" -> ", t.CallStack().Select(f => f.Name));
                return t.CallStackDepth;
            });
            var r = it.Execute("t.star", code).Globals["out"];
            return $"{Repr.Of(r)}|{stack}";
        }

        Assert.Equal(Run(Engine.TreeWalker), Run(Engine.Bytecode));
    }

    // ---------------------------------------------------------------- Roadmap Enhancements

    /// <summary>The bytecode VM is now the default execution engine when STARLARK_ENGINE is unset.</summary>
    [Fact]
    public void DefaultEngineIsBytecode()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("STARLARK_ENGINE"), "tree", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Environment.GetEnvironmentVariable("STARLARK_ENGINE"), "treewalker", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        var it = new Interpreter();
        Assert.Equal(Engine.Bytecode, it.Engine);
        Assert.Equal(new BigInteger(42), it.Eval("40 + 2"));
    }

    /// <summary>CompiledProgram compiles once and executes cleanly across multiple Interpreter instances and CompiledModuleLoader.</summary>
    [Fact]
    public void CompiledProgramRunsRepeatedlyAcrossInterpreters()
    {
        var dialect = Dialect.Standard with { EnableTopLevelStmt = true };
        var compiler = new Interpreter { Dialect = dialect };
        var libProg = compiler.Compile("math_lib.star", "def sq(x):\n    return x * x\n");
        var mainProg = compiler.Compile("main.star", "load('math_lib.star', 'sq')\nr = sq(9)\n");

        Assert.Contains("== sq", libProg.Disassemble());
        for (int i = 0; i < 3; i++)
        {
            var runIt = new Interpreter
            {
                Dialect = dialect,
                CompiledModuleLoader = id => id == "math_lib.star" ? libProg : null,
            };
            var mod = runIt.Execute(mainProg);
            Assert.Equal(new BigInteger(81), mod.Globals["r"]);
        }
    }

    /// <summary>AsyncSourceLoader fetches load()ed modules asynchronously without blocking a single-threaded SynchronizationContext.</summary>
    [Fact]
    public async Task AsyncSourceLoaderLoadsModulesWithoutBlockingSingleThreadedContext()
    {
        var pump = new SingleThreadPump();
        var result = await pump.RunAsync(async () =>
        {
            var it = new Interpreter
            {
                Dialect = Dialect.Standard with { EnableTopLevelStmt = true },
                AsyncSourceLoader = async (id, ct) =>
                {
                    await Task.Delay(10, ct);
                    return id switch
                    {
                        "a.star" => "load('b.star', 'B')\nA = B + 10\n",
                        "b.star" => "B = 32\n",
                        _ => null,
                    };
                },
            };
            var mod = await it.ExecuteAsync("main.star", "load('a.star', 'A')\nres = A\n");
            return mod.Globals["res"];
        });
        Assert.Equal(new BigInteger(42), result);
    }

    /// <summary>Cooperative futures run spawn/all_of/parallel_map/first_of on a single thread without spawning OS worker threads.</summary>
    [Fact]
    public async Task CooperativeFuturesRunWithoutWorkerThreadsOnSingleThreadedContext()
    {
        var pump = new SingleThreadPump();
        var (sum, mapped, firstVal, peakConcurrency) = await pump.RunAsync(async () =>
        {
            var it = new Interpreter
            {
                Dialect = Dialect.Standard with
                {
                    EnableTopLevelStmt = true,
                    EnableFutures = true,
                    EnableNondeterministicFutures = true,
                },
                FutureLimits = new FutureLimits { RunCooperative = true },
            };
            const string src = """
                def double(x):
                    return x * 2
                f1 = spawn(double, 10)
                f2 = spawn(double, 11)
                vals = all_of([f1, f2])
                s = vals[0] + vals[1]
                m = parallel_map(double, [1, 2, 3, 4])
                f3 = spawn(double, 7)
                idx, v = first_of([f3])
                """;
            var mod = await it.ExecuteAsync("coop.star", src);
            return (mod.Globals["s"], Repr.Of(mod.Globals["m"]), mod.Globals["v"], it.LastRunStats!.PeakConcurrency);
        });
        Assert.Equal(new BigInteger(42), sum);
        Assert.Equal("[2, 4, 6, 8]", mapped);
        Assert.Equal(new BigInteger(14), firstVal);
        Assert.Equal(1, peakConcurrency);
    }

    /// <summary>Frozen task-safe module functions are shared zero-copy across futures tasks.</summary>
    [Fact]
    public void ZeroCopyFrozenModuleFunctionsCrossToFuturesTasks()
    {
        var it = new Interpreter
        {
            Dialect = Dialect.Standard with { EnableTopLevelStmt = true, EnableFutures = true },
            SourceLoader = id => id == "pure.star" ? "FACTOR = 3\ndef tri(x):\n    return x * FACTOR\n" : null,
        };
        var mod = it.Execute("main.star", """
            load("pure.star", "tri")
            r = parallel_map(tri, [1, 2, 3, 4])
            """);
        var triFn = Assert.IsType<StarFunction>(it.Execute("check.star", "load('pure.star', 'tri')\nf = tri\n").Globals["f"]);
        Assert.True(triFn.IsTaskSafeFrozen);
        Assert.Equal("[3, 6, 9, 12]", Repr.Of(mod.Globals["r"]));
    }

    /// <summary>Tier-2 CIL JIT compiles hot leaf functions, matches VM semantics, honors step limits, and deoptimizes cleanly on errors.</summary>
    [Fact]
    public void Tier2CilJitAcceleratesHotLeafFunctionsAndDeoptimizesOnErrors()
    {
        var it = new Interpreter { Dialect = Dialect.Standard with { EnableTopLevelStmt = true } };
        var jit = Starlark.Jit.StarlarkJit.Enable(it, hotThreshold: 20);
        Assert.NotNull(jit);

        const string src = """
            def f(a, b):
                x = a * 3 + b
                if x > 100:
                    return x - 50
                return x + 1

            def run():
                t = 0
                for i in range(500):
                    t = f(t % 70, i % 13)
                return t

            r = run()
            """;
        var jitRes = it.Execute("jit.star", src).Globals["r"];
        Assert.True(jit!.CompiledFunctionCount >= 1, "Expected hot leaf function `f` to be JIT-compiled");

        var vmRes = new Interpreter { Dialect = Dialect.Standard with { EnableTopLevelStmt = true } }.Execute("jit.star", src).Globals["r"];
        Assert.Equal(vmRes, jitRes);

        // Verify clean deoptimization on a runtime error (division by zero) produces exact VM traceback.
        const string errSrc = """
            def div(a, b):
                return a // b
            for i in range(1, 40):
                _ = div(100, i)
            x = div(100, 0)
            """;
        var errIt = new Interpreter { Dialect = Dialect.Standard with { EnableTopLevelStmt = true } };
        Starlark.Jit.StarlarkJit.Enable(errIt, hotThreshold: 10);
        var ex = Assert.Throws<StarlarkException>(() => errIt.Execute("deopt.star", errSrc));
        Assert.Contains("division by zero", ex.RawMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("in div", ex.MessageWithStack());
    }

    /// <summary>Starlark.Generator emits strongly-typed, cached CompiledProgram bindings from AdditionalFiles *.star scripts.</summary>
    [Fact]
    public void SourceGeneratorProducesTypedPrecompiledScriptBindings()
    {
        var it = new Interpreter { Dialect = Dialect.Standard with { EnableTopLevelStmt = true } };
        var mod = Starlark.Generated.GeneratedSampleScript.Execute(it);
        Assert.Equal(new BigInteger(42), mod.Globals["VALUE"]);
        var called = Starlark.Generated.GeneratedSampleScript.CallAddScaled(it, mod, new BigInteger(5), new BigInteger(6), new BigInteger(2));
        Assert.Equal(new BigInteger(22), called);
    }

    /// <summary>VmDebugger supports breakpoints, StepOver/StepInto stepping, and live frame/local inspection.</summary>
    [Fact]
    public void VmDebuggerBreakpointsSteppingAndLocalsInspection()
    {
        const string src = """
            def helper(n):
                y = n * 2
                return y + 1

            a = 10
            b = helper(a)
            c = b + 5
            """;
        var visited = new List<(string Fn, int Line, object? LocalA, object? LocalY)>();
        var dbg = new Starlark.Eval.Vm.VmDebugger(ctx =>
        {
            var top = ctx.Frames[^1];
            top.Locals.TryGetValue("a", out var a);
            top.Locals.TryGetValue("y", out var y);
            visited.Add((ctx.Function, ctx.Line, a, y));
            return Starlark.Eval.Vm.VmStepMode.StepInto;
        });
        dbg.AddBreakpoint("dbg.star", 2);

        var it = new Interpreter
        {
            Dialect = Dialect.Standard with { EnableTopLevelStmt = true },
            Debugger = dbg,
        };
        var mod = it.Execute("dbg.star", src);
        Assert.Equal(new BigInteger(26), mod.Globals["c"]);
        Assert.Contains(visited, v => v.Fn == "helper" && v.Line == 2);
        Assert.Contains(visited, v => v.Fn == "helper" && v.Line == 3 && Equals(v.LocalY, new BigInteger(20)));
    }

    /// <summary>VmProfiler records per-function step/call counts and emits folded flamegraph stacks.</summary>
    [Fact]
    public void VmProfilerCollectsStepsCallsAndFoldedStacks()
    {
        const string src = """
            def inner(x):
                return x + 1
            def outer(n):
                t = 0
                for i in range(n):
                    t += inner(i)
                return t
            r = outer(25)
            """;
        var profiler = new Starlark.Eval.Vm.VmProfiler(sampleEvery: 1);
        var it = new Interpreter
        {
            Dialect = Dialect.Standard with { EnableTopLevelStmt = true },
            Profiler = profiler,
        };
        var mod = it.Execute("prof.star", src);
        Assert.Equal(new BigInteger(325), mod.Globals["r"]);
        Assert.Equal(25, profiler.FunctionCalls["prof.star:inner"]);
        Assert.Equal(1, profiler.FunctionCalls["prof.star:outer"]);
        Assert.True(profiler.FunctionSteps["prof.star:inner"] > 0);
        string folded = profiler.ToFoldedStacks();
        Assert.Contains("prof.star:<module>;prof.star:outer;prof.star:inner ", folded);
    }

    /// <summary>LoadMethod/CallMethod and Builtin FastHandlers preserve exact Starlark evaluation order and results.</summary>
    [Fact]
    public void LoadMethodAndFastHandlersPreserveExactSemanticsAndEvaluationOrder()
    {
        // Evaluation order: `obj.missing(fail('boom'))` must fail on missing attribute BEFORE evaluating arguments.
        var it = new Interpreter { Dialect = Dialect.Standard with { EnableTopLevelStmt = true } };
        var ex = Assert.Throws<StarlarkException>(() => it.Execute("t.star", "x = [1].missing(fail('boom'))\n"));
        Assert.Contains("missing", ex.RawMessage);
        Assert.DoesNotContain("boom", ex.RawMessage);

        // Verify hot fast paths match TreeWalker identically.
        AssertEnginesMatch("""
            xs = []
            for i in range(10):
                xs.append(i)
            d = {'a': 1, 'b': 2}
            r = (
                len(xs), abs(-7), abs(-2.5), ord('A'), chr(66),
                min(9, 4), max(9, 4), int(3.9), float(5), str(123),
                type(1), type(1.5), type(True), type(None),
                d.get('a'), d.get('z', 99), d.get('z'),
                xs[3],
            )
            """, "r");
    }

    /// <summary>Arrow lambdas execute identically on TreeWalker and Bytecode VM, pass static typechecking, and work in Eval.</summary>
    [Fact]
    public void ArrowLambdasExecuteIdenticallyOnBothEnginesAndTypecheck()
    {
        const string src = """
            inc = x => x + 1
            zero = () => 42
            add = (a, b = 10) => a + b
            curry = x => y => x * 10 + y
            vararg = (*xs, **kw) => (len(xs), len(kw))
            items = [struct(name = "c", score = 3), struct(name = "a", score = 1), struct(name = "b", score = 2)]
            ordered = [it.name for it in sorted(items, key = x => x.score)]
            adders = [(x, k = k) => x + k for k in range(4)]
            r = (
                inc(5),
                zero(),
                add(7),
                add(7, 3),
                curry(4)(2),
                vararg(1, 2, 3, a = 9),
                ordered,
                [f(10) for f in adders],
                ((a, b) => a * b)(6, 7),
            )
            """;
        var dialect = Dialect.Standard with
        {
            EnableTopLevelStmt = true,
            EnableTypes = DialectTypes.Enable,
            EnableArrowLambda = true,
        };
        var treeIt = new Interpreter { Engine = Engine.TreeWalker, Dialect = dialect };
        var vmIt = new Interpreter { Engine = Engine.Bytecode, Dialect = dialect };
        Assert.Empty(vmIt.Typecheck("arrows.star", src).Errors);

        var treeVal = treeIt.Execute("arrows.star", src).Globals["r"];
        var vmVal = vmIt.Execute("arrows.star", src).Globals["r"];
        Assert.Equal(Repr.Of(treeVal), Repr.Of(vmVal));
        Assert.Equal("(6, 42, 17, 10, 42, (3, 1), [\"a\", \"b\", \"c\"], [10, 11, 12, 13], 42)", Repr.Of(vmVal));
        Assert.Equal(new BigInteger(7), vmIt.Eval("((a, b) => a + b)(3, 4)"));
    }

    /// <summary>Tier-2 CIL JIT compiles both default-argument lambdas and free-variable capturing closures and deoptimizes cleanly on errors.</summary>
    [Fact]
    public void Tier2JitCompilesDefaultArgAndCapturingLambdas()
    {
        const string src = """
            def make_adder(offset):
                return x => x + offset

            def run():
                default_adders = [(x, k = k) => x + k for k in range(10)]
                capture_adders = [make_adder(k) for k in range(10)]
                total = 0
                for i in range(100):
                    total += default_adders[i % 10](i)
                    total += default_adders[i % 10](i, 1)
                    total += capture_adders[i % 10](i)
                return total

            r = run()
            """;
        var dialect = Dialect.Standard with { EnableTopLevelStmt = true, EnableArrowLambda = true };
        var tree = new Interpreter { Engine = Engine.TreeWalker, Dialect = dialect }.Execute("jit_lam.star", src).Globals["r"];
        var jitIt = new Interpreter { Engine = Engine.Bytecode, Dialect = dialect };
        var jit = Starlark.Jit.StarlarkJit.Enable(jitIt, hotThreshold: 20);
        var jitVal = jitIt.Execute("jit_lam.star", src).Globals["r"];
        Assert.Equal(Repr.Of(tree), Repr.Of(jitVal));
        if (Starlark.Jit.StarlarkJit.IsSupported)
        {
            Assert.NotNull(jit);
            Assert.True(jit!.CompiledFunctionCount >= 2, $"Expected >= 2 compiled lambdas, got {jit.CompiledFunctionCount}");
        }

        // Verify clean deoptimization on missing required arg and runtime type error inside a JIT-compiled capturing closure.
        var errMissing = Assert.Throws<StarlarkException>(() => jitIt.Execute("deopt_missing.star", """
            f = (x, k = 1) => x + k
            for i in range(30):
                f(i)
            f()
            """));
        Assert.Contains("Missing parameter `x`", errMissing.RawMessage);

        var errType = Assert.Throws<StarlarkException>(() => jitIt.Execute("deopt_cap.star", """
            def make(offset):
                return x => x + offset
            f = make(5)
            for i in range(30):
                f(i)
            f("bad")
            """));
        Assert.Contains("+", errType.RawMessage);
    }

    /// <summary>FutureLimits.CaptureClosures safely snapshots captured enclosing locals into frozen task state while preserving default FUT-ISO-002.</summary>
    [Fact]
    public void FuturesCaptureClosuresSnapshotsEnclosingLocalsSafely()
    {
        const string src = """
            def compute(factor, extra):
                items = [1, 2]
                # Spawn a capturing arrow lambda, then mutate `items` in the spawner to prove snapshot isolation.
                fut = spawn(x => x * factor + len(items) + extra, 10)
                items.append(999)
                mapped = parallel_map(x => x * factor + extra, [1, 2, 3, 4])
                return (fut.get(), mapped, len(items))

            r = compute(3, 5)
            """;
        var dialect = Dialect.Standard with { EnableTopLevelStmt = true, EnableFutures = true, EnableArrowLambda = true };

        // Default FutureLimits still enforces strict FUT-ISO-002.
        foreach (var engine in new[] { Engine.Bytecode, Engine.TreeWalker })
        {
            var strict = new Interpreter { Engine = engine, Dialect = dialect };
            var ex = Assert.Throws<StarlarkException>(() => strict.Execute("strict.star", src));
            Assert.Contains("captures variables of a function that is still running", ex.RawMessage);
        }

        // With CaptureClosures = true, both engines snapshot and freeze captured locals identically.
        foreach (var engine in new[] { Engine.Bytecode, Engine.TreeWalker })
        {
            var it = new Interpreter
            {
                Engine = engine,
                Dialect = dialect,
                FutureLimits = new FutureLimits { CaptureClosures = true },
            };
            var res = it.Execute("cap.star", src).Globals["r"];
            // fut.get() = 10 * 3 + 2 (snapshot before append!) + 5 = 37; mapped = [8, 11, 14, 17]; len(items) = 3.
            Assert.Equal("(37, [8, 11, 14, 17], 3)", Repr.Of(res));

            // Captured mutable collections are frozen inside the task.
            var mutateErr = Assert.Throws<StarlarkException>(() => it.Execute("cap_mut.star", """
                def bad():
                    xs = [1]
                    return spawn(() => xs.append(2)).get()
                bad()
                """));
            Assert.Contains("frozen", mutateErr.RawMessage, StringComparison.OrdinalIgnoreCase);

            // Non-copyable captured values (e.g. a future) are still rejected.
            var futureErr = Assert.Throws<StarlarkException>(() => it.Execute("cap_fut.star", """
                def bad():
                    f = spawn(() => 1)
                    try_inner = spawn(() => f)
                    return (f.get(), try_inner.get())
                bad()
                """));
            Assert.Contains("future cannot be passed to a task", futureErr.RawMessage, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Tier-2 CIL JIT executes every supported arithmetic, bitwise, comparison, short-circuit, constant, and control-flow opcode identically to TreeWalker.</summary>
    [Fact]
    public void Tier2JitCoversAllSupportedOpcodesAndDeoptimization()
    {
        const string src = """
            G = 7
            S = "ok"

            def make_calc(offset):
                def calc(a, b, f = 1.5, flag = True):
                    if not flag:
                        return
                    x = (a + b) - (a * 2)
                    y = (a // 2) + (a % 3)
                    z = ((a & 15) | (b ^ 3)) + ((a << 1) >> 1)
                    u = (-x) + (+b) + (~a)
                    c1 = (a == b) or (a != b)
                    c2 = (a < b) and (a <= b)
                    c3 = (a > b) or (a >= b)
                    fv = (f / 2.0) + (f * 2.0)
                    picked = S if (c1 and (c2 or c3)) else ""
                    n = 0
                    if picked and (a > 0):
                        n = y + z + u + G + offset
                        n += 1
                    elif a < 0:
                        return 1
                    return n + fv
                return calc

            def run():
                fn = make_calc(5)
                last = None
                for i in range(1, 40):
                    last = fn(i, i + 2)
                    _ = fn(i, i + 2, 2.5, False)
                return last

            r = run()
            """;
        var dialect = Dialect.Standard with { EnableTopLevelStmt = true };
        var tree = new Interpreter { Engine = Engine.TreeWalker, Dialect = dialect }.Execute("jit_all.star", src).Globals["r"];
        var jitIt = new Interpreter { Engine = Engine.Bytecode, Dialect = dialect };
        var jit = Starlark.Jit.StarlarkJit.Enable(jitIt, hotThreshold: 10);
        var jitVal = jitIt.Execute("jit_all.star", src).Globals["r"];
        Assert.Equal(Repr.Of(tree), Repr.Of(jitVal));
        if (Starlark.Jit.StarlarkJit.IsSupported)
        {
            Assert.True(jit!.CompiledFunctionCount >= 1);
        }

        // Unassigned global and division-by-zero deoptimize cleanly with exact error messages.
        var ex = Assert.Throws<StarlarkException>(() => jitIt.Execute("jit_unassigned_global.star", """
            def f(x):
                return x + LATER if x == 25 else x + 1
            for i in range(26):
                f(i)
            LATER = 1
            """));
        Assert.Contains("LATER", ex.RawMessage);

        var divEx = Assert.Throws<StarlarkException>(() => jitIt.Execute("jit_div0.star", """
            def g(x):
                return 10 // (25 - x)
            for i in range(26):
                g(i)
            """));
        Assert.Contains("division by zero", divEx.RawMessage, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>CompiledProgram metadata, Disassembler formatting, and VmDebugger stepping/breakpoints cover all public VM diagnostic APIs.</summary>
    [Fact]
    public void CompiledProgramDisassemblerAndDebuggerApisWork()
    {
        var it = new Interpreter { Dialect = Dialect.Standard with { EnableTopLevelStmt = true } };
        const string src = """
            def helper(n, k = 2):
                s = 0
                for i in range(n):
                    s += i + k
                return s
            xs = [1, 2]
            xs.append(helper(3))
            r = xs[2]
            """;
        var prog = it.Compile("diag.star", src);
        Assert.Equal("diag.star", prog.FileName);
        Assert.Equal(it.Dialect, prog.Dialect);
        Assert.False(prog.AllowGlobalReassign);
        string disasm = prog.Disassemble();
        Assert.Contains("ForRangePush", disasm);
        Assert.Contains("CallMethod", disasm);
        Assert.Contains("MakeFunction", disasm);

        int hits = 0;
        var dbg = new Starlark.Eval.Vm.VmDebugger(ctx =>
        {
            hits++;
            Assert.Equal("diag.star", ctx.FileName);
            Assert.True(ctx.Line >= 1);
            Assert.True(ctx.Column >= 1);
            Assert.NotEmpty(ctx.Function);
            Assert.True(ctx.Steps >= 0);
            Assert.NotEmpty(ctx.Frames);
            Assert.NotNull(ctx.Frames[^1].Locals);
            if (hits == 1) return Starlark.Eval.Vm.VmStepMode.StepInto;
            if (hits == 2) return Starlark.Eval.Vm.VmStepMode.StepOver;
            if (hits == 3) return Starlark.Eval.Vm.VmStepMode.StepOut;
            return Starlark.Eval.Vm.VmStepMode.Continue;
        });
        dbg.AddBreakpoint("diag.star", 2);
        Assert.True(dbg.RemoveBreakpoint("diag.star", 2));
        dbg.AddBreakpoint("diag.star", 4);
        dbg.SetMode(Starlark.Eval.Vm.VmStepMode.Continue);
        var profiler = new Starlark.Eval.Vm.VmProfiler(sampleEvery: 1);
        it.Debugger = dbg;
        it.Profiler = profiler;
        var mod = it.Execute(prog);
        Assert.Equal(new BigInteger(9), mod.Globals["r"]);
        Assert.True(hits >= 3);
        Assert.NotEmpty(profiler.FunctionSteps);
        Assert.NotEmpty(profiler.FunctionCalls);
        Assert.NotEmpty(profiler.FoldedStacks);
        Assert.Contains("diag.star:helper", profiler.ToFoldedStacks());
    }

    private static void AssertEnginesMatch(string code, string globalName)
    {
        var dialect = Dialect.Standard with { EnableTopLevelStmt = true, EnableTypes = DialectTypes.Enable, EnableFStrings = true };
        var tree = new Interpreter { Engine = Engine.TreeWalker, Dialect = dialect }.Execute("t.star", code).Globals[globalName];
        var vm = new Interpreter { Engine = Engine.Bytecode, Dialect = dialect }.Execute("t.star", code).Globals[globalName];
        Assert.Equal(Repr.Of(tree), Repr.Of(vm));
    }

    /// <summary>Minimal single-threaded SynchronizationContext for testing deadlock-free async VM suspension.</summary>
    private sealed class SingleThreadPump : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public Task<T> RunAsync<T>(Func<Task<T>> body)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                SetSynchronizationContext(this);
                var task = body();
                task.ContinueWith(t =>
                {
                    if (t.IsFaulted) tcs.TrySetException(t.Exception!.InnerExceptions);
                    else if (t.IsCanceled) tcs.TrySetCanceled();
                    else tcs.TrySetResult(t.Result);
                    _queue.CompleteAdding();
                }, TaskScheduler.Default);

                foreach (var (cb, st) in _queue.GetConsumingEnumerable())
                {
                    cb(st);
                }
            }) { IsBackground = true };
            thread.Start();
            return tcs.Task;
        }
    }
}
