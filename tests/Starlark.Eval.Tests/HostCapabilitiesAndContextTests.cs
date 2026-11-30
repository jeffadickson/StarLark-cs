using System.Numerics;
using Starlark.Eval;
using Starlark.Syntax;

namespace Starlark.Eval.Tests;

/// <summary>
/// Verification tests for per-run host context (<c>HOST-RUN-004</c>), capability listing (<c>HOST-SAFE-005</c>),
/// and zero ambient authority in the default universe (<c>HOST-SAFE-006</c>).
/// </summary>
public class HostCapabilitiesAndContextTests
{
    private sealed record RequestState(string Tenant, int Multiplier);

    /// <summary>One registered function serves multiple runs using per-run HostContext&lt;T&gt; and ScriptThread.GetHostContext&lt;T&gt; without closures.</summary>
    [Fact]
    public async Task PerRunHostContextServesMultipleRunsAndFuturesTasks()
    {
        var it = new Interpreter
        {
            Dialect = Dialect.Standard with { EnableTopLevelStmt = true, EnableFutures = true },
        };
        it.Register("scale", (HostContext<RequestState> ctx, int v) => $"{ctx.Value.Tenant}:{v * ctx.Value.Multiplier}", threadSafe: true);
        it.Register("tenant_via_thread", (ScriptThread t) => t.GetHostContext<RequestState>().Tenant, threadSafe: true);

        const string src = """
            def run():
                a = scale(5)
                b = tenant_via_thread()
                c = spawn(scale, 7).get()
                return (a, b, c)
            r = run()
            """;

        // Static checker hides HostContext<T> from the script-visible parameter list.
        Assert.Empty(it.Typecheck("ctx.star", src).Errors);

        var prog = it.Compile("ctx.star", src);
        var m1 = it.Execute(prog, new RequestState("acme", 2));
        var m2 = it.Execute(prog, new RequestState("globex", 10));
        var m3 = await it.ExecuteAsync("ctx.star", src, new RequestState("initech", 3));
        var m4 = await it.ExecuteAsync(prog, new RequestState("umbrella", 4));

        Assert.Equal("(\"acme:10\", \"acme\", \"acme:14\")", Repr.Of(m1.Globals["r"]));
        Assert.Equal("(\"globex:50\", \"globex\", \"globex:70\")", Repr.Of(m2.Globals["r"]));
        Assert.Equal("(\"initech:15\", \"initech\", \"initech:21\")", Repr.Of(m3.Globals["r"]));
        Assert.Equal("(\"umbrella:20\", \"umbrella\", \"umbrella:28\")", Repr.Of(m4.Globals["r"]));

        // Previous HostContext (null) is restored after each Execute overload.
        Assert.Null(it.HostContext);

        // Missing or mismatched HostContext produces a clean StarlarkException.
        var missing = Assert.Throws<StarlarkException>(() => it.Execute("bad.star", "r = scale(1)\n"));
        Assert.Contains("requires a per-run host context", missing.RawMessage);
        var wrong = Assert.Throws<StarlarkException>(() => it.Execute("bad.star", "r = scale(1)\n", "wrong-type"));
        Assert.Contains("expected host context of type 'RequestState'", wrong.RawMessage);
    }

    /// <summary>GetCapabilities and VisibleNames accurately report built-in names, host registrations, dialect flags, and loaders before execution.</summary>
    [Fact]
    public void CapabilityListingReportsAllExposedNamesAndLoaders()
    {
        var it = new Interpreter();
        var baseline = it.GetCapabilities();
        Assert.Empty(baseline.HostNames);
        Assert.False(baseline.HasSourceLoader);
        Assert.False(baseline.HasAsyncSourceLoader);
        Assert.False(baseline.HasCompiledModuleLoader);
        Assert.DoesNotContain("spawn", baseline.UniverseNames);

        it.Dialect = Dialect.Standard with { EnableFutures = true };
        it.Register("host_add", (int a, int b) => a + b);
        it.DefineValue("tenant_limit", 42);
        it.SourceLoader = _ => null;
        it.AsyncSourceLoader = (_, _) => ValueTask.FromResult<string?>(null);

        var caps = it.GetCapabilities();
        Assert.Equal(["host_add", "tenant_limit"], caps.HostNames);
        Assert.Contains("host_add", caps.UniverseNames);
        Assert.Contains("tenant_limit", caps.UniverseNames);
        Assert.Contains("spawn", caps.UniverseNames);
        Assert.Contains("parallel_map", caps.UniverseNames);
        Assert.Contains("all_of", caps.UniverseNames);
        Assert.True(caps.HasSourceLoader);
        Assert.True(caps.HasAsyncSourceLoader);
        Assert.False(caps.HasCompiledModuleLoader);
        Assert.Equal(caps.UniverseNames, it.VisibleNames);
    }

    /// <summary>With no host registrations, the default universe contains only pure deterministic Starlark names and zero ambient authority.</summary>
    [Fact]
    public void DefaultUniverseHasNoAmbientAuthority()
    {
        var it = new Interpreter();
        var caps = it.GetCapabilities();

        string[] expectedPureUniverse =
        [
            "False", "None", "True",
            "abs", "acos", "all", "any", "asin", "atan", "atan2",
            "bool", "bytes", "ceil", "chr", "cos", "degrees", "dict", "dir",
            "enum", "enumerate", "eval_type", "exp", "fail", "field", "float", "floor",
            "getattr", "hasattr", "hash", "hypot", "int", "isinstance", "isinf", "isnan",
            "json", "len", "list", "log", "log2", "max", "min", "ord", "pow", "print",
            "radians", "range", "record", "repr", "reversed", "round",
            "set", "sin", "sorted", "sqrt", "str", "struct",
            "tan", "trunc", "tuple", "type", "typing", "utf16", "zip",
        ];
        Array.Sort(expectedPureUniverse, StringComparer.Ordinal);

        Assert.Equal(expectedPureUniverse, caps.UniverseNames);
        Assert.Empty(caps.HostNames);
        Assert.False(caps.HasSourceLoader);
        Assert.False(caps.HasAsyncSourceLoader);
        Assert.False(caps.HasCompiledModuleLoader);

        string[] forbiddenAuthority =
        [
            "open", "file", "read", "write", "os", "sys", "env", "getenv",
            "http", "fetch", "socket", "net", "time", "now", "clock", "sleep",
            "random", "exec", "eval", "import", "process", "shell",
        ];
        foreach (var bad in forbiddenAuthority)
        {
            Assert.DoesNotContain(bad, caps.UniverseNames);
        }
    }
}
