using System.Numerics;
using Starlark.Eval;
using Starlark.Syntax;

namespace Starlark.Eval.Tests;

/// <summary>Tests for all string-like ASCII methods on <c>bytes</c> (<c>LANG-LIB-004</c>).</summary>
public class BytesMethodsTests
{
    private static Interpreter New() => new()
    {
        Dialect = Dialect.Standard with { EnableTopLevelStmt = true, EnableTypes = DialectTypes.Enable },
    };

    /// <summary>Case transformations and ASCII classification predicates work on both engines and preserve non-ASCII bytes.</summary>
    [Fact]
    public void CaseAndClassificationMethodsMatchPythonAsciiSemantics()
    {
        const string src = """
            r = (
                b"hello world".upper(),
                b"HELLO World".lower(),
                b"hELLO world".capitalize(),
                b"".capitalize(),
                b"hello, 2nd world!".title(),
                b"abcXYZ".isalpha(),
                b"abc1".isalpha(),
                b"".isalpha(),
                b"0123456789".isdigit(),
                b"12a".isdigit(),
                b"abc123".isalnum(),
                b"abc 123".isalnum(),
                b" \t\n\r\x0b\x0c".isspace(),
                b" a ".isspace(),
                b"abc123".islower(),
                b"123".islower(),
                b"ABC123".isupper(),
                b"123".isupper(),
                b"Hello World".istitle(),
                b"Hello world".istitle(),
                b"123".istitle(),
                b"\xffabc".upper(),
                b"\xffABC".lower(),
            )
            """;
        var vm = New().Execute("bytes_case.star", src).Globals["r"];
        var tw = new Interpreter { Engine = Engine.TreeWalker, Dialect = New().Dialect }.Execute("bytes_case.star", src).Globals["r"];
        Assert.Equal(Repr.Of(tw), Repr.Of(vm));
        Assert.Equal(
            "(b\"HELLO WORLD\", b\"hello world\", b\"Hello world\", b\"\", b\"Hello, 2Nd World!\", " +
            "True, False, False, True, False, True, False, True, False, True, False, True, False, True, False, False, " +
            "b\"\\xffABC\", b\"\\xffabc\")",
            Repr.Of(vm));
    }

    /// <summary>Strip, affix, search, count, replace, join, split, rsplit, splitlines, and partition methods behave identically on both engines.</summary>
    [Fact]
    public void SearchStripSplitJoinReplaceAndPartitionMethodsWork()
    {
        const string src = """
            r = (
                b"  \thi\r\n ".strip(),
                b"  hi  ".lstrip(),
                b"  hi  ".rstrip(),
                b"xxhixx".strip(b"x"),
                b"xxhixx".lstrip(b"x"),
                b"xxhixx".rstrip(b"x"),
                b"foobar".startswith(b"foo"),
                b"foobar".startswith((b"baz", b"foo")),
                b"foobar".startswith(b"bar", 3),
                b"foobar".endswith(b"bar"),
                b"foobar".endswith((b"baz", b"bar")),
                b"foobar".endswith(b"foo", 0, 3),
                b"prefix_val".removeprefix(b"prefix_"),
                b"prefix_val".removeprefix(b"other_"),
                b"val_suffix".removesuffix(b"_suffix"),
                b"val_suffix".removesuffix(b"_other"),
                b"ababa".find(b"ba"),
                b"ababa".rfind(b"ba"),
                b"ababa".find(b"zz"),
                b"ababa".index(b"ba", 2),
                b"ababa".rindex(b"ba", 0, 4),
                b"banana".count(b"an"),
                b"abc".count(b""),
                b"banana".replace(b"a", b"o", 2),
                b"ab".replace(b"", b"-"),
                b",".join([b"a", b"b", b"c"]),
                b"  a\tb  c ".split(),
                b"  a\tb  c ".split(None, 1),
                b"  a\tb  c ".rsplit(None, 1),
                b"a,b,c".split(b",", 1),
                b"a,b,c".rsplit(b",", 1),
                b"a\nb\r\nc\rd".splitlines(),
                b"a\nb\r\nc".splitlines(True),
                b"a=b=c".partition(b"="),
                b"a=b=c".rpartition(b"="),
                b"abc".partition(b"="),
                b"abc".rpartition(b"="),
            )
            """;
        var vmIt = New();
        var twIt = new Interpreter { Engine = Engine.TreeWalker, Dialect = vmIt.Dialect };
        var vm = vmIt.Execute("bytes_ops.star", src).Globals["r"];
        var tw = twIt.Execute("bytes_ops.star", src).Globals["r"];
        Assert.Equal(Repr.Of(tw), Repr.Of(vm));
        Assert.Contains("b\"bonona\"", Repr.Of(vm));
        Assert.Contains("b\"-a-b-\"", Repr.Of(vm));
        Assert.Contains("b\"a,b,c\"", Repr.Of(vm));
    }

    /// <summary>Error paths, memory budgets, and static type checking for bytes methods behave cleanly.</summary>
    [Fact]
    public void BytesMethodsRespectErrorsMemoryBudgetAndTypechecker()
    {
        var it = New();
        Assert.Contains("not found", Assert.Throws<StarlarkException>(() => it.Execute("t", "b'abc'.index(b'z')\n")).RawMessage);
        Assert.Contains("not found", Assert.Throws<StarlarkException>(() => it.Execute("t", "b'abc'.rindex(b'z')\n")).RawMessage);
        Assert.Contains("Empty separator", Assert.Throws<StarlarkException>(() => it.Execute("t", "b'abc'.split(b'')\n")).RawMessage);
        Assert.Contains("Empty separator", Assert.Throws<StarlarkException>(() => it.Execute("t", "b'abc'.partition(b'')\n")).RawMessage);
        Assert.Throws<StarlarkException>(() => it.Execute("t", "b'abc'.startswith('a')\n"));
        Assert.Throws<StarlarkException>(() => it.Execute("t", "b'abc'.startswith(('a',))\n"));
        Assert.Throws<StarlarkException>(() => it.Execute("t", "b','.join(['a'])\n"));

        // Memory budget bounds replace() and join() on bytes.
        var limited = New();
        limited.MaxAllocatedBytes = 1024;
        var ex1 = Assert.Throws<ExecutionLimitException>(() => limited.Execute("m1", "x = (b'a' * 100).replace(b'a', b'x' * 50)\n"));
        Assert.Equal("memory", ex1.Limit);
        var ex2 = Assert.Throws<ExecutionLimitException>(() => limited.Execute("m2", "x = b','.join([b'x' * 200] * 10)\n"));
        Assert.Equal("memory", ex2.Limit);

        // Static type checker knows every bytes method return type.
        var tc = it.Typecheck("tc.star", """
            def f(b: bytes) -> (bytes, bool, int, list[bytes], (bytes, bytes, bytes)):
                u: bytes = b.upper().lower().strip().replace(b"a", b"b").removeprefix(b"x").removesuffix(b"y")
                ok: bool = b.startswith(b"a") and b.endswith(b"z") and b.isalpha() and b.isdigit()
                n: int = b.find(b"a") + b.count(b"b")
                parts: list[bytes] = b.split(b",")
                tri: (bytes, bytes, bytes) = b.partition(b"=")
                return (u, ok, n, parts, tri)
            """);
        Assert.Empty(tc.Errors);
    }
}
