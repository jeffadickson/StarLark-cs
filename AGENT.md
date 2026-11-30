# starlark-cs: orientation for AI agents and people

This project is its own repository (`dev\starlark-cs`, remote https://github.com/jeffadickson/StarLark-cs). It was
moved out of the old `clipforge` container repo on 2026-11-02. The spec lives in `docs\spec`; `starlark-rust-src`
is an ignored reference copy of https://github.com/facebook/starlark-rust kept as a sibling (`..\starlark-rust-src`).
Paths below are relative to `starlark-cs\` unless stated. Facts here were checked against the tree on 2026-11-05; when
in doubt, the files win.

## 1. What this is

A C# 15 (.NET 11.0) implementation of the Starlark language, shipped as four MIT-licensed NuGet libraries (`1.0.0-rc.1`):

- `src/Starlark.Syntax`: a port of the starlark-rust lexer, parser, AST, dialects (including opt-in `EnableArrowLambda`),
  validation and lint suppressions (`Lexer.cs`, `RawLexer.cs`, `Parser.cs`, `Ast.cs`, `AstModule.cs`, `Dialect.cs`,
  `Validation.cs`, `TypeExprUnpack.cs`, `CodeMap.cs`, `Diagnostics.cs`, ...).
- `src/Starlark.Eval`: default **heap-frame bytecode VM** (`Vm/`: `StarVal.cs`, `Opcode.cs`, `CodeObject.cs`,
  `CompiledProgram.cs`, `VmResolver.cs`, `BytecodeCompiler.cs`, `VmState.cs`, `Vm.cs`, `VmDebug.cs`, `Disassembler.cs`)
  alongside the reference tree walker (`Engine.TreeWalker`, trimmable via `Starlark.Eval.EnableTreeWalker=false`).
  Main files: `Interpreter.cs` (`Execute`, `ExecuteAsync`, `Compile`, `Call<T>`, `Eval`, `Typecheck`, `Register`/`Expose`/`DefineValue`/`Define`,
  `HostContext`, `VisibleNames`/`GetCapabilities`, `SourceLoader`/`AsyncSourceLoader`/`CompiledModuleLoader`, limits),
  `ExecutionContext.cs`, `ExecutionLimits.cs`, `Builtins.cs`, `Methods.cs` (including `LANG-LIB-004` `bytes` methods),
  `Ops.cs`, `StringFormat.cs`, `Values.cs`, `Json.cs`, `TypeValues.cs`/`Ty.cs`/`UserTypes.cs`, `Interop.cs`/`HostTypes.cs`/`HostValue.cs`/`HostJson.cs`,
  `ScriptThread.cs` (`ScriptThread`, `HostContext<T>`, `InterpreterCapabilities`), `StackGuard.cs`, `Utf16String.cs`,
  `Futures/` (`FutureRun.cs`, `StarFuture.cs`, `Isolation.cs`, `FutureBuiltins.cs`), `TypeCheck/`, and `Lib/` (`std/approx_math.star`, `std/queue.star`).
- `src/Starlark.Jit`: optional Tier-2 CIL `DynamicMethod` JIT (`StarlarkJit.Enable(interpreter)`) for hot leaf functions,
  default-arg lambdas, and capturing closures (`LoadFree`), with transparent deoptimization.
- `src/Starlark.Generator`: optional Roslyn `IIncrementalGenerator` validating `<AdditionalFiles Include="*.star" />` at build
  time (`SLK0001`) and emitting cached `CompiledProgram` bindings.
- Design decisions: ints use unboxed `int64` on the VM with seamless `BigInteger` promotion; strings default to **UTF-8**
  elements (`Interpreter.StringElements = StringElements.Utf16` gives Java/.NET offsets); floats print like Go/Rust.

References (read-only): `..\starlark-rust-src` and `docs\spec` (`spec.md` plus `conformance/{go,java,rust}`, `starlark_test.py`, `util.bzl`).

### Layout
- `Starlark.slnx`: solution with 28 projects:
  - src: `Starlark.Syntax`, `Starlark.Eval`, `Starlark.Jit`, `Starlark.Generator`;
  - tests: `Starlark.Apps.Tests`, `Starlark.Eval.Tests`, `Starlark.Fuzz.Tests`, `Starlark.Syntax.Tests`;
  - apps: `Adventure`, `BuildRules`, `ConfigInspector`, `Examples`, `GameAI`, `PolicyEngine`, `Basic`, `Mandelbrot`,
    `ParallelBuilds`, `RayTracer`, `ReportPipeline`;
  - tools: `CoverageReport`, `Compress`, `Trace`, `CommentCheck`, `PrettyPrint`, `ExampleSync`, `Serve`, `WebCheck`,
    `BuildSite`.
  Not in the .slnx: `tools/Soak`, `tools/MutantReport`, `web/Playground`, `bench/Starlark.Bench`, `bench/Starlark.Profile`, `bench/Starlark.RustCompare`.
- Packaging & CI: `LICENSE` (MIT), `CHANGELOG.md`, `Directory.Build.props` (`1.0.0-rc.1`), `.github/workflows/ci.yml`.
- `examples/programs/*.star` (122 files): example programs that double as tests; run by `tests/Starlark.Eval.Tests/ExampleProgramTests.cs`.
- `web/Playground`: the interpreter and the BASIC machine compiled to WebAssembly (`Run` and cooperative `RunAsync`).
- Documentation: `README.md`, `docs/MANUAL.md`, `docs/vm-design.md`, `docs/site/`, `docs/DEVIATIONS.md`, `docs/futures-design.md`,
  `docs/perf-rust-comparison.md`, `docs/requirements/*.sdoc` (StrictDoc).

### Build, test, tools
- Build/test: `dotnet build Starlark.slnx -c Release` and `dotnet test Starlark.slnx -c Release`. CI runs in `.github/workflows/ci.yml` on Ubuntu and Windows.
- Traceability: `dotnet run --project tools/Trace/Trace.csproj -c Release` (must exit 0 with 0 unmapped test classes).
- Packaging: `dotnet pack src/Starlark.{Syntax,Eval,Jit,Generator}/*.csproj -c Release -o artifacts/nupkg`.
- Site: `dotnet run --project tools/BuildSite -- --check` builds and verifies `site-out/` in headless Edge/Chrome.
- Fuzz tests are deterministic: env `STARLARK_FUZZ_ITERATIONS` (default 2000) and `STARLARK_FUZZ_SEED` (default 1).
- Mutation testing: `stryker-config.json` (Stryker.NET via `dotnet-tools.json`; scheduled weekly in CI).

### Test framework (standing decision)
Tests stay on **xunit** (2.9.3; Fuzz tests also use FsCheck.Xunit and Hedgehog). Tests carry XML doc comments; keep doing that.
All tests run with **0 skipped** (the three previously skipped `NondeterministicFuturesTests` were fixed and re-enabled for RC1).

## 2. Requirements and conformance

- Requirements: `docs/requirements/{futures,host_interface,language,quality}.sdoc` (StrictDoc). Every Implemented requirement
  names its verifying tests; `tools/Trace` verifies 100% traceability in CI.
- Upstream conformance: Go, Java, and Rust suites (`ConformanceTests.cs`), Go float/set suites (`GoSuiteTests.cs`),
  starlark-rust lexer/parser goldens + 167 corpus files (`Starlark.Syntax.Tests`), spec examples, manual samples (`ManualTests.cs`).

## 3. Post-RC1 / Active work

- `MaxAllocatedBytes` bounds single allocations only; combine with `MaxSteps`, `Timeout`, and a process memory cap.
- `QA-TST-006` (expand Stryker.NET mutation runs across remaining files) and `QA-TST-007` (14-hour overnight soak run).
- GitHub Issue #1 (comments accuracy review) and Wasmtime sandbox half of Issue #2.

## History
`git log` is the record. Milestones: initial import, spec-following interpreter rework, json/typing, static type checker,
`utf16` type, example programs, execution limits, futures and host futures, sample apps and TRS-80 Level II BASIC,
UTF-8 default, WebAssembly playground, README/manual/deep dive, heap-frame bytecode VM promoted to default + C# 15 / .NET 11
modernization + `Starlark.Jit` + `Starlark.Generator` + arrow lambdas, and **`1.0.0-rc.1`** (MIT NuGet packages, CI, `bytes`
methods, per-run `HostContext<T>`, `GetCapabilities()`, zero skipped tests, 100% traceability).
