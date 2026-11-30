# Starlark for .NET

`starlark-cs` is an implementation of the [Starlark](https://github.com/bazelbuild/starlark) language in C# for .NET 11 (C# 15), licensed under the [MIT License](LICENSE).
Starlark is a small, Python-like language for configuration and for extending applications: deterministic, hermetic,
and safe to run code you did not write.

```csharp
var it = new Interpreter();
it.Register("add", (int a, int b) => a + b);
var module = it.Execute("main.star", "total = add(2, 3) * 10\n");
// module.Globals["total"] is 50
```

## Highlights

- **Heap-frame Bytecode VM (default engine):** Constant .NET stack depth (100,000+ script call frames on a 1 MB thread), unboxed 16-byte `StarVal` scalars, compile-once `CompiledProgram` caching, lock-free inline caches, and optional zero-overhead `IVmDebugger` / `VmProfiler`. The reference `Engine.TreeWalker` remains available (`STARLARK_ENGINE=tree`) and trimmable in AOT/WASM builds (`Starlark.Eval.EnableTreeWalker=false`).
- **Optional Tier-2 CIL JIT (`Starlark.Jit`) & Source Generator (`Starlark.Generator`):** `StarlarkJit.Enable(it)` compiles hot leaf functions and lambdas (including default arguments and closures) to `DynamicMethod` with transparent deoptimization; `Starlark.Generator` validates `.star` files at build time and emits cached `CompiledProgram` bindings.
- **Deterministic Futures & Cooperative Async:** `parallel_map`, `spawn`, `all_of`, opt-in `first_of`, `ExecuteAsync`, `AsyncSourceLoader`, `FutureLimits.RunCooperative` (zero OS threads for UI/WASM hosts), and opt-in `FutureLimits.CaptureClosures`.
- **Static Type Checker & Ergonomics:** Checks records, enums, structs, `bytes` methods, bundled packages, and C# host signatures; opt-in arrow lambdas (`Dialect.EnableArrowLambda`: `x => x + 1`, `(a, b = 1) => a + b`).
- **Safety Budgets & Capability Auditing:** Uncatchable step, wall-clock, cancellation, call-depth, and single-allocation memory caps (`ExecutionLimitException`), `GetCapabilities()` / `VisibleNames`, zero ambient authority by default, and per-run `HostContext<T>`.
- **Typed Interop & WebAssembly:** `Register`, `Expose` (`[Expose]` / `[Hide]`), `DefineValue`, `Call<T>`, and the same library runs in a browser via WebAssembly.

It passes the conformance data of the Go, Java and Rust implementations, and its robustness rule is that no input may
crash, hang or exhaust the host process.

## NuGet Packages (`1.0.0-rc.1`)

| Package | Description |
|---|---|
| `Starlark.Syntax` | Lexer, parser, AST, dialects, validator, source-map diagnostics. |
| `Starlark.Eval` | Bytecode VM, reference tree walker, type checker, futures, interop, bundled `std/` packages. |
| `Starlark.Jit` | Optional Tier-2 CIL `DynamicMethod` JIT compiler for hot VM functions and closures. |
| `Starlark.Generator` | Optional Roslyn incremental source generator for build-time `.star` validation and bindings. |

## Documentation

- [Manual](docs/MANUAL.md): embedding, host functions, limits, dialects, futures, types, packages, reference tables.
- [Bytecode VM Design & Benchmarks](docs/vm-design.md): architecture, C# 15 / .NET 11 features, VM and Tier-2 JIT benchmarks.
- [Implementation deep dive](docs/site/deep-dive.html), with live examples and a playground that run in the browser.
- [Deviations](docs/DEVIATIONS.md) from the specification and the other implementations.
- [Futures design](docs/futures-design.md), [Changelog](CHANGELOG.md), and the [requirements](docs/requirements) (StrictDoc).

## Build, test, and pack

```sh
dotnet build Starlark.slnx -c Release
dotnet test Starlark.slnx -c Release
dotnet run --project tools/Trace/Trace.csproj -c Release
dotnet pack src/Starlark.Syntax/Starlark.Syntax.csproj -c Release -o artifacts/nupkg
dotnet pack src/Starlark.Eval/Starlark.Eval.csproj -c Release -o artifacts/nupkg
dotnet pack src/Starlark.Jit/Starlark.Jit.csproj -c Release -o artifacts/nupkg
dotnet pack src/Starlark.Generator/Starlark.Generator.csproj -c Release -o artifacts/nupkg
```

Build the documentation site, with the WebAssembly playground, and check it in a headless browser (Edge or Chrome):

```sh
dotnet run --project tools/BuildSite -- --check
dotnet run --project tools/Serve -- site-out 8766
```

Then open http://localhost:8766/deep-dive.html.

## Layout

| Folder | Contents |
|---|---|
| `src/Starlark.Syntax` | Lexer, parser, syntax tree, dialects (a port of the starlark-rust front end). |
| `src/Starlark.Eval` | Heap-frame bytecode VM (`Vm/`), tree walker, values, built-ins, futures, type checker, interop, bundled `std/` packages. |
| `src/Starlark.Jit` | Optional Tier-2 CIL `DynamicMethod` JIT companion library. |
| `src/Starlark.Generator` | Optional Roslyn `IIncrementalGenerator` for build-time `.star` validation and bindings. |
| `tests/` | Syntax, evaluation, VM/JIT, fuzz/property tests, and sample application tests. |
| `apps/` | Eleven sample programs, including a TRS-80 Level II BASIC interpreter written in Starlark. |
| `examples/programs` | 122 example programs that double as tests. |
| `web/Playground` | The WebAssembly build (sync and cooperative async). |
| `tools/` | C# helper programs: soak testing, traceability, coverage reporting, comment checking, site builder/checker. |
| `docs/` | Manual, VM design, deep dive, design notes, requirements. |
