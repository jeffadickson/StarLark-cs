# A bytecode VM for starlark-cs on .NET 11: design

Status: **default engine** (`Engine.Bytecode` is now the default on `Interpreter`; `Engine.TreeWalker` remains available as a reference oracle via `Interpreter.Engine = Engine.TreeWalker` or `STARLARK_ENGINE=tree`, and can be trimmed out in AOT/WASM builds with `Starlark.Eval.EnableTreeWalker=false`).

## 1. Goals, in order

1. **No stack overflow, by construction.** Script calls and `load()` chains do not use the .NET call stack, so recursion depth is limited by a budget and never by the thread's stack (verified at 100,000+ frames and 200-deep `load()` chains on a 1 MB thread).
2. **The same behaviour as the tree walker, exactly.** The same results, error messages, error locations, determinism, and limits. Differential fuzzing verifies 1,000 generated programs on both engines on every test run.
3. **Faster and dramatically lower allocation.** Measured against the tree walker in `bench/Starlark.Profile --engine all` (section 2).
4. **Everything else keeps working:** budgets, futures (threaded, inline, cooperative single-threaded, host-async, and async `load()`), the type checker, interop, `ScriptThread`, debugger/profiler hooks, browser WebAssembly, native AOT, and optional Tier-2 CIL JIT.

Not goals: changing the language, replacing the type checker, or a separate heap. Container and string values stay ordinary .NET objects on .NET's garbage collector, while primitive scalars (`None`, `bool`, `int64`, `double`) travel unboxed inside a 16-byte `StarVal` struct on the VM stack, in frame locals, and inside `StarList`.

## 2. Measured performance on .NET 11.0 GA

`dotnet run -c Release --project bench/Starlark.Profile -- --engine all --seconds 0.8`:

| Workload | TreeWalker | Bytecode VM | VM + Tier-2 JIT | VM speedup | JIT speedup | TreeWalker KB | Bytecode VM KB | Alloc reduction |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `loops` | 65.623 ms | 29.397 ms | 14.614 ms | **2.23x** | **4.49x** | 7,615.1 | 49.0 | **-99.4%** |
| `calls` | 57.976 ms | 18.312 ms | 9.851 ms | **3.17x** | **5.89x** | 26,023.9 | 55.4 | **-99.8%** |
| `strings` | 29.687 ms | 19.642 ms | 19.369 ms | **1.51x** | **1.53x** | 18,959.3 | 12,794.7 | -32.5% |
| `lists` | 10.385 ms | 6.413 ms | 6.393 ms | **1.62x** | **1.62x** | 2,727.3 | 1,222.3 | -55.2% |
| `dicts` | 6.605 ms | 3.048 ms | 3.128 ms | **2.17x** | **2.11x** | 2,143.0 | 636.3 | **-70.3%** |
| `records` | 11.478 ms | 5.193 ms | 5.365 ms | **2.21x** | **2.14x** | 4,662.1 | 1,557.0 | **-66.6%** |
| `closures` | 109.709 ms | 38.233 ms | 16.207 ms | **2.87x** | **6.77x** | 34,596.6 | 75.2 | **-99.8%** |
| `bigints` | 0.515 ms | 0.407 ms | 0.417 ms | **1.27x** | **1.24x** | 223.7 | 240.7 | +7.6% |
| `floats` | 139.362 ms | 27.628 ms | 27.837 ms | **5.04x** | **5.01x** | 30,714.0 | 50.8 | **-99.8%** |
| `parse` | 1.870 ms | 1.851 ms | 1.877 ms | 1.01x | 1.00x | 1,086.9 | 1,086.9 | 0.0% |

Why the gains are largest on `closures` (6.77x with Tier-2 JIT / 2.87x VM), `calls` (5.89x JIT / 3.17x VM), `floats` (5.04x), `loops` (4.49x JIT), `records` (2.21x), and `dicts` (2.17x):
- **Unboxed `StarVal` everywhere:** `None`, `bool`, `int64`, and `double` live inline in a 16-byte struct (`object? Ref; long Bits`) on the VM stack, in frame locals, inside `StarList._vals`, and in pre-unboxed `StarFunction.ValDefaults`, eliminating >99% of allocations on numeric, call-heavy, and closure-heavy workloads.
- **Slot addressing & fused superinstructions:** `ForRangePush` runs `for i in range(...)` without allocating `StarRange`; `IncLocal` updates int64 counters in place; `LoadMethod` + `CallMethod` invoke built-in methods with zero `BoundMethod` allocations and zero-alloc fast paths for `list.append(x)` and `dict.get(k[, d])`.
- **Lock-free monomorphic inline caches:** `CodeObject.AttrCaches` stores immutable `AttrIcEntry` objects atomically for `GetAttr` (`StarRecord` direct `Values[fieldIndex]`) and `LoadMethod`, remaining 100% thread-safe across concurrent futures workers.
- **Zero-alloc `Builtin.FastHandler`:** Hot builtins (`len`, `range`, `int`, `float`, `bool`, `str`, `ord`, `chr`, `abs`, `min`, `max`, `type`) read `ReadOnlySpan<StarVal>` directly off the VM stack without allocating `object?[]`.
- **Additive step-batch accounting:** A single decrement-and-branch check per instruction in the dispatch loop never overwrites steps charged inside `Ops` or `StackGuard`.
- **Optional Tier-2 CIL JIT (`Starlark.Jit`):** Compiles hot leaf `CodeObject`s — including lambdas and functions with default arguments (`ValDefaults`) and captured free variables (`Opcode.LoadFree`) — to `DynamicMethod` operating directly on `StarVal[]` with exact step budgets and transparent deoptimization back to the bytecode VM on errors.

## 3. Architecture & companion projects

```
source ─► Lexer/Parser ─► AST ─► VmResolver (slots, cells, globals)
       ─► BytecodeCompiler (iterative worklist + verifier) ─► CodeObject / CompiledProgram
       ─► Vm.Run / Vm.DriveAsync (StarVal[] stack, struct VmFrame[], VmIterator[], ICs)
            └─► optional Starlark.Jit Tier-2 CIL DynamicMethod for hot leaf functions
```

| Project / File | Contents |
|---|---|
| `src/Starlark.Eval/Vm/StarVal.cs` | 16-byte tagged value struct (`Ref`, `Bits`; `default == Unassigned`), zero-box scalars, .NET 11 `Math.BigMul` overflow check. |
| `src/Starlark.Eval/Vm/Opcode.cs` | Compact byte opcodes including `ForRangePush`, `IncLocal`, `GetAttr`, `LoadMethod`, `CallMethod`, `Load`. |
| `src/Starlark.Eval/Vm/CodeObject.cs` | Immutable compiled unit, `LineTable`, `ReferencedGlobalSlots`, `CapturesEnclosingLocal`, lock-free `AttrCaches`, and `IVmJitCompiler` hook. |
| `src/Starlark.Eval/Vm/CompiledProgram.cs` | Public compile-once, execute-many `CompiledProgram` API (`Interpreter.Compile` / `Execute` / `ExecuteAsync` / `CompiledModuleLoader`). |
| `src/Starlark.Eval/Vm/VmResolver.cs` | Static scope/slot/cell/global resolver using C# 15 `union VarBinding(...)`. |
| `src/Starlark.Eval/Vm/BytecodeCompiler.cs` | Exhaustive AST-to-bytecode compiler (`closed` AST hierarchies), iterative nested-function queue, and `BytecodeVerifier`. |
| `src/Starlark.Eval/Vm/VmState.cs` | Contiguous `StarVal[]`, `VmFrame[]`, `VmIterator[]`, and C# 15 `union BuiltinOutcome(...)`. |
| `src/Starlark.Eval/Vm/Vm.cs` | Main dispatch loop (`RunLoop`), heap-frame `load()` + async `AsyncSourceLoader`, builtin continuations (`sorted`/`min`/`max`), and `DriveAsync`. |
| `src/Starlark.Eval/Vm/VmDebug.cs` | Zero-overhead-when-detached `IVmDebugger` / `VmDebugger` (breakpoints, stepping, locals) and `VmProfiler` (folded flamegraph stacks). |
| `src/Starlark.Eval/Vm/Disassembler.cs` | Text disassembler for golden tests and diagnostics. |
| `src/Starlark.Jit/` | Optional Tier-2 CIL `DynamicMethod` JIT (`StarlarkJit.Enable(interpreter)`) guarded by `RuntimeFeature.IsDynamicCodeCompiled`. |
| `src/Starlark.Generator/` | Roslyn `IIncrementalGenerator` validating `<AdditionalFiles Include="*.star" />` at build time (`SLK0001`) and emitting cached `CompiledProgram` bindings. |

## 4. Public API

```csharp
public enum Engine { TreeWalker, Bytecode }
public Engine Engine { get; set; } // defaults to Engine.Bytecode; STARLARK_ENGINE=tree selects reference TreeWalker

// Compile-once, execute-many
public CompiledProgram Compile(string filename, string source);
public Module Execute(CompiledProgram program);
public Task<Module> ExecuteAsync(CompiledProgram program);
public Func<string, CompiledProgram?>? CompiledModuleLoader { get; set; }

// Cooperative async execution & async load()
public Func<string, CancellationToken, ValueTask<string?>>? AsyncSourceLoader { get; set; }
public Task<Module> ExecuteAsync(string filename, string source);
public Task<object?> CallValueAsync(object? callee, IReadOnlyList<object?> args, ...);

// Optional Tier-2 JIT, debugger, and profiler hooks
public Vm.IVmJitCompiler? JitCompiler { get; set; }
public Vm.IVmDebugger? Debugger { get; set; }
public Vm.VmProfiler? Profiler { get; set; }

// Optional ergonomic lambdas & futures closure value-capture
Dialect.Standard with { EnableArrowLambda = true }   // x => x + 1, (a, b = 1) => a + b, () => 42
new FutureLimits { CaptureClosures = true }          // deep-copy & freeze captured locals for spawn/parallel_map
```

## 5. Futures & cooperative async integration

1. **O(1) closure capture check (`FUT-ISO-002`):** `Isolation.CapturesLiveFrame` reads `code.CapturesEnclosingLocal`. When `FutureLimits.CaptureClosures = true` is opted in, captured enclosing locals (`VmCell[]` / enclosing frames) are deep-copied and frozen into a private task snapshot at spawn time so tasks still share no mutable state with the spawner.
2. **Single-array-per-module snapshotting & zero-copy frozen sharing (`FUT-ISO-003`):** `Isolation.SnapshotVm` copies only `code.ReferencedGlobalSlots` once per source module, and shares already-frozen task-safe module functions (`IsTaskSafeFrozen`) in O(1) with zero allocation.
3. **Uncollected future checks (`FUT-LIF-003` / `FUT-LIF-004`):** `VmFrame.SpawnedBefore` is checked on every function `Return` and before `FreezeModuleGlobals`.
4. **Deterministic additive step budgets (`FUT-DET-001` / `FUT-BUD-001`):** Pending VM step batches flush additively before any native/futures call and never overwrite steps charged inside `Ops` or `StackGuard`.
5. **1 MB worker stacks:** Worker threads on `Engine.Bytecode` use 1 MB stacks instead of 16 MB.
6. **Cooperative single-threaded futures (`FutureLimits.RunCooperative`):** Enqueues tasks without spawning OS threads and yields via `Task.Yield()` between tasks under `ExecuteAsync` — keeping UI threads and Blazor WebAssembly (`web/Playground/Program.cs` `RunAsync`) responsive.
7. **Async `load()` (`Interpreter.AsyncSourceLoader`):** Suspends the VM cleanly on `Opcode.Load` under `ExecuteAsync`, fetches module source without blocking, and resumes on a heap `VmFrame`.

## 6. C# 15 and .NET 11 features leveraged

- **C# 15 `closed` hierarchies** (`Expr`, `LiteralExpr`, `Argument`, `AssignTarget`, `Clause`, `Stmt`, `TypeNode`, `FStringElement`, `Ty`, `Definition`).
- **C# 15 `union` types** (`VarBinding`, `BuiltinOutcome`).
- **C# 15 labeled loop control** (`break dispatch;` / `continue dispatch;`).
- **C# 15 collection expression arguments** (`[with(ReferenceEqualityComparer.Instance)]`, `[with(capacity: ...)]`).
- **.NET 11 `Math.BigMul(long, long, out long)`**, correctly-rounded `(double)BigInteger`, `Utf8.IndexOfInvalidSubsequence` + SIMD `Ascii.IsValid`, `TextInfo.ToUpper(Rune)`/`ToLower(Rune)`, `System.Threading.Lock`, `[FeatureSwitchDefinition("Starlark.Eval.EnableTreeWalker")]`, Runtime Async (`runtime-async=on`), and `Process.RunAndCaptureText`.

## 7. Comparison with starlark-rust and Go

| | starlark-rust | starlark-go | starlark-cs VM |
|---|---|---|---|
| Execution | bytecode VM, ~83 instructions | bytecode VM, ~75 opcodes | bytecode VM + ICs + optional `Starlark.Jit` Tier-2 CIL |
| Values | own heap, own GC | Go's GC | 16-byte `StarVal` (unboxed scalars + `StarList`) + .NET GC |
| Call stack | interpreter stack, bounded | Go's growable stacks | heap frames (`VmFrame[]`): constant .NET stack |
| Async suspension | no | no | cooperative `ExecuteAsync`, async `load()`, cooperative futures |
| Build-time AOT bindings | no | no | `Starlark.Generator` Roslyn source generator |
| Step & memory budgets | step only | step only | deterministic step + memory + timeout + cancellation |
| Browser WASM & Native AOT | separate WASM build | separate WASM build | same library (`EnableTreeWalker=false` trimmable) |


