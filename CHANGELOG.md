# Changelog

All notable changes to `starlark-cs` are documented in this file.

## [1.0.0-rc.1] - 2026-11-29

First release candidate of `starlark-cs` for .NET 11 / C# 15.

### Added
- **Default heap-frame Bytecode VM (`Engine.Bytecode`):**
  - Unboxed 16-byte `StarVal` representation across operand stack, locals, `StarList`, and pre-unboxed `StarFunction.ValDefaults`.
  - Constant .NET stack depth (verified to 100,000+ script call frames and 200-deep `load()` chains on a 1 MB thread).
  - Fused `ForRangePush` / `IncLocal`, `LoadMethod` / `CallMethod` with lock-free monomorphic inline caches, and zero-alloc `Builtin.FastHandler`.
  - Compile-once, execute-many `CompiledProgram` API (`Interpreter.Compile`, `Execute(CompiledProgram)`, `ExecuteAsync(CompiledProgram)`, `CompiledModuleLoader`).
  - Zero-overhead-when-detached `IVmDebugger` / `VmDebugger` and `VmProfiler` (folded flamegraph stacks).
  - Reference `Engine.TreeWalker` remains available (`STARLARK_ENGINE=tree`) and trimmable in AOT/WASM builds (`Starlark.Eval.EnableTreeWalker=false`).
- **Optional companion packages:**
  - `Starlark.Jit`: Tier-2 CIL `DynamicMethod` JIT (`StarlarkJit.Enable(interpreter)`) for hot leaf functions, default-argument lambdas, and capturing closures (`LoadFree`), with transparent deoptimization on errors (up to 6.77x on `closures`, 5.89x on `calls`).
  - `Starlark.Generator`: Roslyn `IIncrementalGenerator` validating `<AdditionalFiles Include="*.star" />` at build time (`SLK0001`) and emitting cached `CompiledProgram` bindings.
- **Deterministic Futures & Cooperative Async:**
  - `parallel_map`, `spawn`, `all_of`, and opt-in `first_of` / `future.done()`.
  - `ExecuteAsync` / `CallValueAsync`, `Interpreter.AsyncSourceLoader`, `FutureLimits.RunCooperative`, zero-copy frozen module sharing (`IsTaskSafeFrozen`), and opt-in `FutureLimits.CaptureClosures`.
- **Language & Standard Library:**
  - Full Starlark spec conformance (Go, Java, Rust conformance suites), UTF-8 default string indexing (with `StringElements.Utf16` and `utf16` type), `json`, `typing`, `record`, `enum`, `struct`, static type checker, `std/approx_math.star`, and `std/queue.star`.
  - Full string-like ASCII methods on `bytes` (`LANG-LIB-004`).
  - Opt-in ergonomic arrow-lambda syntax (`Dialect.EnableArrowLambda`: `x => x + 1`, `(a, b = 1) => a + b`, `() => 42`).
- **Host Embedding & Security:**
  - Typed interop (`Register`, `Expose`, `[Expose]`/`[Hide]`, `DefineValue`, `Call<T>`), `ScriptThread`, per-run host context (`HostContext<T>`, `Interpreter.HostContext`, `Execute(..., hostContext)` — `HOST-RUN-004`).
  - Pre-run capability auditing (`Interpreter.GetCapabilities()`, `Interpreter.VisibleNames` — `HOST-SAFE-005`) and verified zero ambient authority in the default universe (`HOST-SAFE-006`).
  - Uncatchable step, timeout, cancellation, call-depth, and single-allocation memory budgets (`ExecutionLimitException`).
- **Packaging & CI:**
  - MIT-licensed NuGet packages (`Starlark.Syntax`, `Starlark.Eval`, `Starlark.Jit`, `Starlark.Generator`) with XML documentation, README, and `.snupkg` symbols.
  - GitHub Actions CI workflow (build, full test matrix, requirements traceability via `tools/Trace`, Cobertura coverage gate, `dotnet pack`, and scheduled Stryker.NET mutation testing).

### Fixed
- Re-enabled all three previously skipped `NondeterministicFuturesTests` after eliminating the worker-pool shutdown race in `FutureRun`.
- Made `GoLimitsTests.ATinyStackEndsInAnErrorNotACrash` portable across Linux and Windows thread stack minimums.
- Eliminated all compiler and analyzer warnings across all 28 solution projects.
