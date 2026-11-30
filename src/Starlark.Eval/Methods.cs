using System.Numerics;
using System.Text;

namespace Starlark.Eval;

/// <summary>The method tables for the built-in types, as listed in the spec's "Built-in methods" section.</summary>
public static class Methods
{
    private static readonly Dictionary<string, Method> StringMethods = new();

    /// <summary>
    /// The methods of <see cref="StarUtf16"/>: each string method, run on the underlying text with UTF-16 element
    /// semantics, with <c>utf16</c> arguments accepted wherever a string is, and string results returned as <c>utf16</c>.
    /// </summary>
    private static readonly Lazy<Dictionary<string, Method>> Utf16Methods = new(() =>
        StringMethods.ToDictionary(
            kv => kv.Key,
            kv => (Method)((interp, self, args) =>
            {
                // `args` already holds unwrapped values: BoundMethod maps them before dispatching here.
                using var _ = Strings.Enter(StringElements.Utf16);
                return Utf16.Wrap(kv.Value(interp, ((StarUtf16)self).Value, args));
            })));
    private static readonly Dictionary<string, Method> BytesMethods = new();
    private static readonly Dictionary<string, Method> ListMethods = new();
    private static readonly Dictionary<string, Method> DictMethods = new();
    private static readonly Dictionary<string, Method> SetMethods = new();

    static Methods()
    {
        RegisterStrings();
        RegisterBytes();
        RegisterLists();
        RegisterDicts();
        RegisterSets();
    }

    private static Dictionary<string, Method>? TableFor(object? v) => v switch
    {
        string => StringMethods,
        StarUtf16 => Utf16Methods.Value,
        StarBytes => BytesMethods,
        StarList => ListMethods,
        StarDict => DictMethods,
        StarSet => SetMethods,
        _ => null,
    };

    public static IEnumerable<string> Names(object? v) => v switch
    {
        IHostValue h => h.Attributes(),
        StarStruct s => s.Fields.Select(f => f.Key),
        StarRecord r => r.Type.Fields.Select(f => f.Name),
        StarEnumValue => ["index", "value"],
        StarEnumType => ["values"],
        _ => (IEnumerable<string>?)TableFor(v)?.Keys ?? [],
    };

    public static bool TryGetAttr(object? target, string name, out object? value)
    {
        if (target is IHostValue host)
        {
            return host.TryGetAttribute(name, out value);
        }

        // Namespaces such as `json` and `typing` are structs, and user-defined records carry named fields: both expose them as attributes.
        if (target is StarStruct st && st.TryGet(name, out value))
        {
            return true;
        }

        if (target is StarRecord rec && rec.TryGet(name, out value))
        {
            return true;
        }

        if (target is StarEnumValue ev && (name == "value" || name == "index"))
        {
            value = name == "value" ? ev.Value : new BigInteger(ev.Index);
            return true;
        }

        if (target is StarEnumType et && name == "values")
        {
            value = new Builtin("values", (_, a, k) => new StarList(et.Values));
            return true;
        }

        if (TableFor(target) is { } t && t.TryGetValue(name, out var m))
        {
            value = new BoundMethod(name, target!, m);
            return true;
        }
        value = null;
        return false;
    }

    internal static bool TryGetMethod(object? target, string name, out Method method)
    {
        if (TableFor(target) is { } t && t.TryGetValue(name, out var m))
        {
            method = m;
            return true;
        }
        method = null!;
        return false;
    }

    public static object? GetAttr(object? target, string name)
    {
        if (TryGetAttr(target, name, out var v)) return v;
        if (target is StarModule module) throw new StarlarkException(module.MissingMember(name));
        throw new StarlarkException($"Object of type '{Types.Name(target)}' has no attribute `{name}`: no field or method named `{name}`");
    }

    // ---------------------------------------------------------------- helpers

    private static string StrArg(ArgReader a, string name) => a.Str(name);

    /// <summary>Resolve optional [start, end) arguments against a sequence length, clamping as in the spec's Indexing rules.</summary>
    private static (int Start, int End) Bounds(ArgReader a, int len)
    {
        int Clamp(BigInteger? v, int dflt)
        {
            if (v is null) return dflt;
            var n = v.Value;
            if (n < 0) n += len;
            return (int)BigInteger.Clamp(n, 0, len);
        }
        var s = Clamp(a.OptInt("start"), 0);
        var e = Clamp(a.OptInt("end"), len);
        return (s, e);
    }

    private static bool IsSpace(char c) => char.IsWhiteSpace(c) || c == '\u0085' || c == ' ';

    private static StarList StrList(IEnumerable<string> xs) => new(xs.Select(x => (object?)x));

    // ---------------------------------------------------------------- strings

    private static void RegisterStrings()
    {
        var m = StringMethods;

        var invariantText = System.Globalization.CultureInfo.InvariantCulture.TextInfo;
        m["capitalize"] = (_, self, a) =>
        {
            a.Done();
            var s = (string)self;
            if (s.Length == 0) return s;
            var sb = new StringBuilder(s.Length);
            bool first = true;
            foreach (var r in s.EnumerateRunes())
            {
                sb.Append(first ? invariantText.ToUpper(r) : invariantText.ToLower(r));
                first = false;
            }
            return sb.ToString();
        };
        m["upper"] = (_, self, a) => { a.Done(); return ((string)self).ToUpperInvariant(); };
        m["lower"] = (_, self, a) => { a.Done(); return ((string)self).ToLowerInvariant(); };

        m["title"] = (_, self, a) =>
        {
            a.Done();
            var s = (string)self;
            var sb = new StringBuilder(s.Length);
            bool prevLetter = false;
            foreach (var r in s.EnumerateRunes())
            {
                bool letter = Rune.IsLetter(r);
                sb.Append(letter ? (prevLetter ? invariantText.ToLower(r) : invariantText.ToUpper(r)) : r);
                prevLetter = letter;
            }
            return sb.ToString();
        };

        m["isalpha"] = (_, self, a) => { a.Done(); var s = (string)self; return s.Length > 0 && s.All(char.IsLetter); };
        m["isdigit"] = (_, self, a) => { a.Done(); var s = (string)self; return s.Length > 0 && s.All(char.IsDigit); };
        m["isalnum"] = (_, self, a) => { a.Done(); var s = (string)self; return s.Length > 0 && s.All(char.IsLetterOrDigit); };
        m["isspace"] = (_, self, a) => { a.Done(); var s = (string)self; return s.Length > 0 && s.All(IsSpace); };
        m["islower"] = (_, self, a) =>
        {
            a.Done();
            var s = (string)self;
            return s.Any(c => char.IsLower(c) || char.IsUpper(c)) && !s.Any(char.IsUpper);
        };
        m["isupper"] = (_, self, a) =>
        {
            a.Done();
            var s = (string)self;
            return s.Any(c => char.IsLower(c) || char.IsUpper(c)) && !s.Any(char.IsLower);
        };
        m["istitle"] = (_, self, a) =>
        {
            a.Done();
            var s = (string)self;
            bool anyCased = false, prevCased = false;
            foreach (char c in s)
            {
                bool cased = char.IsUpper(c) || char.IsLower(c);
                if (cased)
                {
                    anyCased = true;
                    // A letter starting a word must be uppercase; one continuing a word, lowercase.
                    if (!prevCased && !char.IsUpper(c)) return false;
                    if (prevCased && !char.IsLower(c)) return false;
                }
                prevCased = cased;
            }
            return anyCased;
        };

        m["elems"] = (_, self, a) => { a.Done(); return new StarElems(self); };
        m["elem_ords"] = (_, self, a) => { a.Done(); return new StarElems(self, ords: true); };
        m["codepoints"] = (_, self, a) => { a.Done(); return new StarElems(self, codepoints: true); };
        m["codepoint_ords"] = (_, self, a) => { a.Done(); return new StarElems(self, ords: true, codepoints: true); };

        m["strip"] = (_, self, a) => Strip((string)self, a.OptStr("cutset"), true, true);
        m["lstrip"] = (_, self, a) => Strip((string)self, a.OptStr("cutset"), true, false);
        m["rstrip"] = (_, self, a) => Strip((string)self, a.OptStr("cutset"), false, true);

        m["startswith"] = (_, self, a) => StartsEnds((string)self, a, starts: true);
        m["endswith"] = (_, self, a) => StartsEnds((string)self, a, starts: false);

        m["removeprefix"] = (_, self, a) =>
        {
            var s = (string)self; var p = StrArg(a, "x");
            return s.StartsWith(p, StringComparison.Ordinal) ? s[p.Length..] : s;
        };
        m["removesuffix"] = (_, self, a) =>
        {
            var s = (string)self; var p = StrArg(a, "x");
            return s.EndsWith(p, StringComparison.Ordinal) ? s[..^p.Length] : s;
        };

        m["find"] = (_, self, a) => Find((string)self, a, last: false, mustExist: false);
        m["rfind"] = (_, self, a) => Find((string)self, a, last: true, mustExist: false);
        m["index"] = (_, self, a) => Find((string)self, a, last: false, mustExist: true);
        m["rindex"] = (_, self, a) => Find((string)self, a, last: true, mustExist: true);

        m["count"] = (_, self, a) =>
        {
            var s = (string)self;
            var sub = StrArg(a, "sub");
            var (st, en) = Bounds(a, Strings.Len(s));
            a.Done();
            return new BigInteger(Strings.CountIn(s, sub, st, en));
        };

        m["replace"] = (_, self, a) =>
        {
            var s = (string)self;
            var old = StrArg(a, "old");
            var neu = StrArg(a, "new");
            var cnt = a.OptInt("count");
            a.Done();
            int max = cnt is { } c && c >= 0 ? (int)BigInteger.Min(c, int.MaxValue) : -1;
            // With an empty `old`, `new` goes between elements; in UTF-8 mode never between the two halves of a surrogate pair.
            bool wholeCodePoints = Strings.Mode == StringElements.Utf8;
            var sb = new StringBuilder();
            int pos = 0, done = 0;
            while (max < 0 || done < max)
            {
                int idx;
                if (old.Length == 0)
                {
                    idx = pos <= s.Length ? pos : -1;
                }
                else
                {
                    idx = s.IndexOf(old, pos, StringComparison.Ordinal);
                }
                if (idx < 0) break;
                // The result is checked against the memory budget as it grows, since one call can multiply the size.
                MemoryBudget.CheckString((long)sb.Length + (idx - pos) + neu.Length + 2);
                sb.Append(s, pos, idx - pos).Append(neu);
                if (old.Length == 0)
                {
                    int width = wholeCodePoints && idx + 1 < s.Length && char.IsSurrogatePair(s[idx], s[idx + 1]) ? 2 : 1;
                    if (idx < s.Length) sb.Append(s, idx, width);
                    pos = idx + width;
                }
                else
                {
                    pos = idx + old.Length;
                }
                done++;
            }
            if (pos < s.Length)
            {
                MemoryBudget.CheckString((long)sb.Length + s.Length - pos);
                sb.Append(s, pos, s.Length - pos);
            }
            return sb.ToString();
        };

        m["join"] = (_, self, a) =>
        {
            var iterable = a.Required("elements");
            a.Done();
            // Every element is a step, and the result is checked as it grows, so neither a long nor a wide join gets past the
            // limits before it is built.
            var sep = (string)self;
            var sb = new StringBuilder();
            bool first = true;
            foreach (var x in Ops.IterateStepped(iterable))
            {
                if (x is not string p) throw Err.Param("elements", "string", x);
                MemoryBudget.CheckString((long)sb.Length + p.Length + (first ? 0 : sep.Length));
                if (!first) sb.Append(sep);
                sb.Append(p);
                first = false;
            }
            return sb.ToString();
        };

        m["split"] = (_, self, a) => Split((string)self, a, right: false);
        m["rsplit"] = (_, self, a) => Split((string)self, a, right: true);

        m["splitlines"] = (_, self, a) =>
        {
            var s = (string)self;
            bool keep = a.Bool("keepends", false);
            a.Done();
            var lines = new List<string>();
            int start = 0;
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\n' || s[i] == '\r')
                {
                    int end = i;
                    if (s[i] == '\r' && i + 1 < s.Length && s[i + 1] == '\n') i++;
                    lines.Add(keep ? s[start..(i + 1)] : s[start..end]);
                    start = i + 1;
                }
            }
            if (start < s.Length) lines.Add(s[start..]);
            return StrList(lines);
        };

        m["partition"] = (_, self, a) => Partition((string)self, a, last: false);
        m["rpartition"] = (_, self, a) => Partition((string)self, a, last: true);

        m["format"] = (_, self, a) =>
        {
            var args = a.Rest();
            var kw = a.RestKw();
            return StringFormat.Format((string)self, args, kw);
        };
    }

    /// <summary>
    /// strip, lstrip and rstrip. The cutset is a set of code points (as the spec says), so a surrogate pair is matched and
    /// removed whole, never half of it.
    /// </summary>
    private static object Strip(string s, string? cutset, bool left, bool right)
    {
        if (cutset is null)
        {
            int a = 0, b = s.Length;
            if (left) while (a < b && IsSpace(s[a])) a++;
            if (right) while (b > a && IsSpace(s[b - 1])) b--;
            return s[a..b];
        }
        var cut = new HashSet<int>();
        for (int i = 0; i < cutset.Length;)
        {
            i += CodePointAt(cutset, i, out int cp);
            cut.Add(cp);
        }
        int st = 0, en = s.Length;
        if (left)
        {
            while (st < en)
            {
                int w = CodePointAt(s, st, out int cp);
                if (!cut.Contains(cp)) break;
                st += w;
            }
        }
        if (right)
        {
            while (en > st)
            {
                int w = en - 2 >= st && char.IsSurrogatePair(s[en - 2], s[en - 1]) ? 2 : 1;
                CodePointAt(s, en - w, out int cp);
                if (!cut.Contains(cp)) break;
                en -= w;
            }
        }
        return s[st..en];
    }

    /// <summary>The code point at <paramref name="i"/> (a lone surrogate counts as itself) and its width in chars.</summary>
    private static int CodePointAt(string s, int i, out int codePoint)
    {
        if (i + 1 < s.Length && char.IsSurrogatePair(s[i], s[i + 1]))
        {
            codePoint = char.ConvertToUtf32(s[i], s[i + 1]);
            return 2;
        }
        codePoint = s[i];
        return 1;
    }

    private static object StartsEnds(string s, ArgReader a, bool starts)
    {
        var arg = a.Required(starts ? "prefix" : "suffix");
        var (st, en) = Bounds(a, Strings.Len(s));
        a.Done();
        bool Test(string p) => Strings.HasAffix(s, p, st, en, starts);
        switch (arg)
        {
            case string p: return Test(p);
            case StarTuple t:
                foreach (var x in t.Items)
                {
                    if (x is not string)
                    {
                        throw Err.Param(starts ? "prefix" : "suffix", "string", x);
                    }
                }
                return t.Items.Any(x => Test((string)x!));
            default:
                throw Err.Param(starts ? "prefix" : "suffix", "string or tuple of strings", arg);
        }
    }

    /// <summary>At most <paramref name="max"/> chars of <paramref name="t"/>, for error messages that quote script values.</summary>
    internal static string Clip(string t, int max = 64) => t.Length <= max ? t : string.Concat(t.AsSpan(0, max), "...");

    private static object Find(string s, ArgReader a, bool last, bool mustExist)
    {
        var sub = StrArg(a, "sub");
        var (st, en) = Bounds(a, Strings.Len(s));
        a.Done();
        int idx = Strings.Search(s, sub, st, en, last, out _);
        if (idx < 0)
        {
            if (mustExist) throw new StarlarkException($"Substring \"{Clip(sub)}\" not found in \"{Clip(s)}\"");
            return new BigInteger(-1);
        }
        return new BigInteger(idx);
    }

    private static object Partition(string s, ArgReader a, bool last)
    {
        var sep = StrArg(a, "x");
        a.Done();
        if (sep.Length == 0) throw new StarlarkException("Empty separator cannot be used for partitioning");
        int idx = last ? s.LastIndexOf(sep, StringComparison.Ordinal) : s.IndexOf(sep, StringComparison.Ordinal);
        if (idx < 0)
        {
            return last ? new StarTuple(["", "", s]) : new StarTuple([s, "", ""]);
        }
        return new StarTuple([s[..idx], sep, s[(idx + sep.Length)..]]);
    }

    private static object Split(string s, ArgReader a, bool right)
    {
        var sepArg = a.Optional("sep");
        var maxArg = a.OptInt("maxsplit");
        a.Done();
        int max = maxArg is { } m && m >= 0 ? (int)BigInteger.Min(m, int.MaxValue) : -1;

        if (sepArg is null)
        {
            return SplitWhitespace(s, max, right);
        }
        if (sepArg is not string sep) throw Err.Param("sep", "string", sepArg);
        if (sep.Length == 0) throw new StarlarkException("Empty separator cannot be used for splitting");

        var parts = new List<string>();
        if (!right)
        {
            int pos = 0;
            while (max < 0 || parts.Count < max)
            {
                int idx = s.IndexOf(sep, pos, StringComparison.Ordinal);
                if (idx < 0) break;
                parts.Add(s[pos..idx]);
                pos = idx + sep.Length;
            }
            parts.Add(s[pos..]);
        }
        else
        {
            int end = s.Length;
            while (max < 0 || parts.Count < max)
            {
                int idx = end - sep.Length < 0 ? -1 : s.LastIndexOf(sep, end - 1, end, StringComparison.Ordinal);
                if (idx < 0) break;
                parts.Add(s[(idx + sep.Length)..end]);
                end = idx;
            }
            parts.Add(s[..end]);
            // Built from the right end and reversed once: inserting at the front each time would be quadratic.
            parts.Reverse();
        }
        return StrList(parts);
    }

    private static object SplitWhitespace(string s, int max, bool right)
    {
        var result = new List<string>();
        if (!right)
        {
            int i = 0;
            while (true)
            {
                while (i < s.Length && IsSpace(s[i])) i++;
                if (i >= s.Length) break;
                if (max >= 0 && result.Count == max)
                {
                    result.Add(s[i..]);
                    return StrList(result);
                }
                int st = i;
                while (i < s.Length && !IsSpace(s[i])) i++;
                result.Add(s[st..i]);
            }
            return StrList(result);
        }

        int j = s.Length;
        while (true)
        {
            while (j > 0 && IsSpace(s[j - 1])) j--;
            if (j <= 0) break;
            if (max >= 0 && result.Count == max)
            {
                result.Add(s[..j]);
                break;
            }
            int en = j;
            while (j > 0 && !IsSpace(s[j - 1])) j--;
            result.Add(s[j..en]);
        }
        result.Reverse();
        return StrList(result);
    }

    // ---------------------------------------------------------------- bytes

    private static bool IsAsciiSpace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0B or 0x0C;
    private static bool IsAsciiUpper(byte b) => b is >= (byte)'A' and <= (byte)'Z';
    private static bool IsAsciiLower(byte b) => b is >= (byte)'a' and <= (byte)'z';
    private static bool IsAsciiAlpha(byte b) => IsAsciiUpper(b) || IsAsciiLower(b);
    private static bool IsAsciiDigit(byte b) => b is >= (byte)'0' and <= (byte)'9';
    private static byte ToAsciiUpper(byte b) => IsAsciiLower(b) ? (byte)(b - 32) : b;
    private static byte ToAsciiLower(byte b) => IsAsciiUpper(b) ? (byte)(b + 32) : b;

    private static byte[] RequireBytes(object? v, string name) =>
        v is StarBytes b ? b.Value : throw Err.Param(name, "bytes", v);

    private static StarList BytesList(IEnumerable<byte[]> xs) => new(xs.Select(x => (object?)new StarBytes(x)));

    private static void RegisterBytes()
    {
        var m = BytesMethods;
        m["elems"] = (_, self, a) => { a.Done(); return new StarElems(self); };

        m["upper"] = (_, self, a) =>
        {
            a.Done();
            var src = ((StarBytes)self).Value;
            var dst = new byte[src.Length];
            for (int i = 0; i < src.Length; i++) dst[i] = ToAsciiUpper(src[i]);
            return new StarBytes(dst);
        };
        m["lower"] = (_, self, a) =>
        {
            a.Done();
            var src = ((StarBytes)self).Value;
            var dst = new byte[src.Length];
            for (int i = 0; i < src.Length; i++) dst[i] = ToAsciiLower(src[i]);
            return new StarBytes(dst);
        };
        m["capitalize"] = (_, self, a) =>
        {
            a.Done();
            var src = ((StarBytes)self).Value;
            if (src.Length == 0) return self;
            var dst = new byte[src.Length];
            dst[0] = ToAsciiUpper(src[0]);
            for (int i = 1; i < src.Length; i++) dst[i] = ToAsciiLower(src[i]);
            return new StarBytes(dst);
        };
        m["title"] = (_, self, a) =>
        {
            a.Done();
            var src = ((StarBytes)self).Value;
            var dst = new byte[src.Length];
            bool prevLetter = false;
            for (int i = 0; i < src.Length; i++)
            {
                bool letter = IsAsciiAlpha(src[i]);
                dst[i] = letter ? (prevLetter ? ToAsciiLower(src[i]) : ToAsciiUpper(src[i])) : src[i];
                prevLetter = letter;
            }
            return new StarBytes(dst);
        };

        m["isalpha"] = (_, self, a) => { a.Done(); var s = ((StarBytes)self).Value; return s.Length > 0 && s.All(IsAsciiAlpha); };
        m["isdigit"] = (_, self, a) => { a.Done(); var s = ((StarBytes)self).Value; return s.Length > 0 && s.All(IsAsciiDigit); };
        m["isalnum"] = (_, self, a) => { a.Done(); var s = ((StarBytes)self).Value; return s.Length > 0 && s.All(b => IsAsciiAlpha(b) || IsAsciiDigit(b)); };
        m["isspace"] = (_, self, a) => { a.Done(); var s = ((StarBytes)self).Value; return s.Length > 0 && s.All(IsAsciiSpace); };
        m["islower"] = (_, self, a) =>
        {
            a.Done();
            var s = ((StarBytes)self).Value;
            bool any = false;
            foreach (byte b in s)
            {
                if (IsAsciiUpper(b)) return false;
                if (IsAsciiLower(b)) any = true;
            }
            return any;
        };
        m["isupper"] = (_, self, a) =>
        {
            a.Done();
            var s = ((StarBytes)self).Value;
            bool any = false;
            foreach (byte b in s)
            {
                if (IsAsciiLower(b)) return false;
                if (IsAsciiUpper(b)) any = true;
            }
            return any;
        };
        m["istitle"] = (_, self, a) =>
        {
            a.Done();
            var s = ((StarBytes)self).Value;
            bool anyCased = false, prevCased = false;
            foreach (byte b in s)
            {
                bool cased = IsAsciiAlpha(b);
                if (cased)
                {
                    anyCased = true;
                    if (!prevCased && !IsAsciiUpper(b)) return false;
                    if (prevCased && !IsAsciiLower(b)) return false;
                }
                prevCased = cased;
            }
            return anyCased;
        };

        m["strip"] = (_, self, a) => StripBytes(((StarBytes)self).Value, a, left: true, right: true);
        m["lstrip"] = (_, self, a) => StripBytes(((StarBytes)self).Value, a, left: true, right: false);
        m["rstrip"] = (_, self, a) => StripBytes(((StarBytes)self).Value, a, left: false, right: true);

        m["startswith"] = (_, self, a) => StartsEndsBytes(((StarBytes)self).Value, a, starts: true);
        m["endswith"] = (_, self, a) => StartsEndsBytes(((StarBytes)self).Value, a, starts: false);

        m["removeprefix"] = (_, self, a) =>
        {
            var s = ((StarBytes)self).Value;
            var p = RequireBytes(a.Required("x"), "x");
            a.Done();
            return s.AsSpan().StartsWith(p) ? new StarBytes(s[p.Length..]) : self;
        };
        m["removesuffix"] = (_, self, a) =>
        {
            var s = ((StarBytes)self).Value;
            var p = RequireBytes(a.Required("x"), "x");
            a.Done();
            return s.AsSpan().EndsWith(p) ? new StarBytes(s[..^p.Length]) : self;
        };

        m["find"] = (_, self, a) => FindBytes(((StarBytes)self).Value, a, last: false, mustExist: false);
        m["rfind"] = (_, self, a) => FindBytes(((StarBytes)self).Value, a, last: true, mustExist: false);
        m["index"] = (_, self, a) => FindBytes(((StarBytes)self).Value, a, last: false, mustExist: true);
        m["rindex"] = (_, self, a) => FindBytes(((StarBytes)self).Value, a, last: true, mustExist: true);

        m["count"] = (_, self, a) =>
        {
            var s = ((StarBytes)self).Value;
            var sub = RequireBytes(a.Required("sub"), "sub");
            var (st, en) = Bounds(a, s.Length);
            a.Done();
            if (st > en) return BigInteger.Zero;
            var slice = s.AsSpan(st, en - st);
            if (sub.Length == 0) return new BigInteger(slice.Length + 1);
            int count = 0, pos = 0;
            while (pos <= slice.Length - sub.Length)
            {
                int idx = slice[pos..].IndexOf(sub);
                if (idx < 0) break;
                count++;
                pos += idx + sub.Length;
            }
            return new BigInteger(count);
        };

        m["replace"] = (_, self, a) =>
        {
            var s = ((StarBytes)self).Value;
            var old = RequireBytes(a.Required("old"), "old");
            var neu = RequireBytes(a.Required("new"), "new");
            var cnt = a.OptInt("count");
            a.Done();
            int max = cnt is { } c && c >= 0 ? (int)BigInteger.Min(c, int.MaxValue) : -1;
            var buf = new List<byte>(s.Length);
            int pos = 0, done = 0;
            while (max < 0 || done < max)
            {
                int idx;
                if (old.Length == 0)
                {
                    idx = pos <= s.Length ? pos : -1;
                }
                else
                {
                    int rel = s.AsSpan(pos).IndexOf(old);
                    idx = rel < 0 ? -1 : pos + rel;
                }
                if (idx < 0) break;
                MemoryBudget.CheckElements((long)buf.Count + (idx - pos) + neu.Length + 1, 1);
                for (int i = pos; i < idx; i++) buf.Add(s[i]);
                buf.AddRange(neu);
                if (old.Length == 0)
                {
                    if (idx < s.Length) buf.Add(s[idx]);
                    pos = idx + 1;
                }
                else
                {
                    pos = idx + old.Length;
                }
                done++;
            }
            if (pos < s.Length)
            {
                MemoryBudget.CheckElements((long)buf.Count + (s.Length - pos), 1);
                for (int i = pos; i < s.Length; i++) buf.Add(s[i]);
            }
            return new StarBytes(buf.ToArray());
        };

        m["join"] = (_, self, a) =>
        {
            var iterable = a.Required("elements");
            a.Done();
            var sep = ((StarBytes)self).Value;
            var buf = new List<byte>();
            bool first = true;
            foreach (var x in Ops.IterateStepped(iterable))
            {
                var p = RequireBytes(x, "elements");
                MemoryBudget.CheckElements((long)buf.Count + p.Length + (first ? 0 : sep.Length), 1);
                if (!first) buf.AddRange(sep);
                buf.AddRange(p);
                first = false;
            }
            return new StarBytes(buf.ToArray());
        };

        m["split"] = (_, self, a) => SplitBytes(((StarBytes)self).Value, a, right: false);
        m["rsplit"] = (_, self, a) => SplitBytes(((StarBytes)self).Value, a, right: true);

        m["splitlines"] = (_, self, a) =>
        {
            var s = ((StarBytes)self).Value;
            bool keep = a.Bool("keepends", false);
            a.Done();
            var lines = new List<byte[]>();
            int start = 0;
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == (byte)'\n' || s[i] == (byte)'\r')
                {
                    int end = i;
                    if (s[i] == (byte)'\r' && i + 1 < s.Length && s[i + 1] == (byte)'\n') i++;
                    lines.Add(keep ? s[start..(i + 1)] : s[start..end]);
                    start = i + 1;
                }
            }
            if (start < s.Length) lines.Add(s[start..]);
            return BytesList(lines);
        };

        m["partition"] = (_, self, a) => PartitionBytes(((StarBytes)self).Value, a, last: false);
        m["rpartition"] = (_, self, a) => PartitionBytes(((StarBytes)self).Value, a, last: true);
    }

    private static object StripBytes(byte[] s, ArgReader a, bool left, bool right)
    {
        var cutArg = a.Optional("cutset");
        a.Done();
        int st = 0, en = s.Length;
        if (cutArg is null)
        {
            if (left) while (st < en && IsAsciiSpace(s[st])) st++;
            if (right) while (en > st && IsAsciiSpace(s[en - 1])) en--;
            return new StarBytes(s[st..en]);
        }
        var cutBytes = RequireBytes(cutArg, "cutset");
        Span<bool> table = stackalloc bool[256];
        foreach (byte b in cutBytes) table[b] = true;
        if (left) while (st < en && table[s[st]]) st++;
        if (right) while (en > st && table[s[en - 1]]) en--;
        return new StarBytes(s[st..en]);
    }

    private static object StartsEndsBytes(byte[] s, ArgReader a, bool starts)
    {
        var arg = a.Required(starts ? "prefix" : "suffix");
        var (st, en) = Bounds(a, s.Length);
        a.Done();
        bool Test(byte[] p)
        {
            if (st > en) return false;
            var slice = s.AsSpan(st, en - st);
            return starts ? slice.StartsWith(p) : slice.EndsWith(p);
        }
        switch (arg)
        {
            case StarBytes b: return Test(b.Value);
            case StarTuple t:
                foreach (var x in t.Items)
                {
                    if (x is not StarBytes) throw Err.Param(starts ? "prefix" : "suffix", "bytes", x);
                }
                return t.Items.Any(x => Test(((StarBytes)x!).Value));
            default:
                throw Err.Param(starts ? "prefix" : "suffix", "bytes or tuple of bytes", arg);
        }
    }

    private static object FindBytes(byte[] s, ArgReader a, bool last, bool mustExist)
    {
        var sub = RequireBytes(a.Required("sub"), "sub");
        var (st, en) = Bounds(a, s.Length);
        a.Done();
        int idx = -1;
        if (st <= en)
        {
            var slice = s.AsSpan(st, en - st);
            int rel = last ? slice.LastIndexOf(sub) : slice.IndexOf(sub);
            if (rel >= 0) idx = st + rel;
        }
        if (idx < 0)
        {
            if (mustExist) throw new StarlarkException("Subsequence not found in bytes");
            return new BigInteger(-1);
        }
        return new BigInteger(idx);
    }

    private static object PartitionBytes(byte[] s, ArgReader a, bool last)
    {
        var sep = RequireBytes(a.Required("x"), "x");
        a.Done();
        if (sep.Length == 0) throw new StarlarkException("Empty separator cannot be used for partitioning");
        int idx = last ? s.AsSpan().LastIndexOf(sep) : s.AsSpan().IndexOf(sep);
        if (idx < 0)
        {
            var empty = new StarBytes([]);
            return last ? new StarTuple([empty, empty, new StarBytes(s)]) : new StarTuple([new StarBytes(s), empty, empty]);
        }
        return new StarTuple([new StarBytes(s[..idx]), new StarBytes(sep), new StarBytes(s[(idx + sep.Length)..])]);
    }

    private static object SplitBytes(byte[] s, ArgReader a, bool right)
    {
        var sepArg = a.Optional("sep");
        var maxArg = a.OptInt("maxsplit");
        a.Done();
        int max = maxArg is { } mx && mx >= 0 ? (int)BigInteger.Min(mx, int.MaxValue) : -1;

        if (sepArg is null)
        {
            var result = new List<byte[]>();
            if (!right)
            {
                int i = 0;
                while (true)
                {
                    while (i < s.Length && IsAsciiSpace(s[i])) i++;
                    if (i >= s.Length) break;
                    if (max >= 0 && result.Count == max) { result.Add(s[i..]); return BytesList(result); }
                    int st = i;
                    while (i < s.Length && !IsAsciiSpace(s[i])) i++;
                    result.Add(s[st..i]);
                }
                return BytesList(result);
            }
            int j = s.Length;
            while (true)
            {
                while (j > 0 && IsAsciiSpace(s[j - 1])) j--;
                if (j <= 0) break;
                if (max >= 0 && result.Count == max) { result.Add(s[..j]); break; }
                int en = j;
                while (j > 0 && !IsAsciiSpace(s[j - 1])) j--;
                result.Add(s[j..en]);
            }
            result.Reverse();
            return BytesList(result);
        }

        var sep = RequireBytes(sepArg, "sep");
        if (sep.Length == 0) throw new StarlarkException("Empty separator cannot be used for splitting");
        var parts = new List<byte[]>();
        if (!right)
        {
            int pos = 0;
            while (max < 0 || parts.Count < max)
            {
                int rel = s.AsSpan(pos).IndexOf(sep);
                if (rel < 0) break;
                parts.Add(s[pos..(pos + rel)]);
                pos += rel + sep.Length;
            }
            parts.Add(s[pos..]);
        }
        else
        {
            int end = s.Length;
            while (max < 0 || parts.Count < max)
            {
                int idx = end < sep.Length ? -1 : s.AsSpan(0, end).LastIndexOf(sep);
                if (idx < 0) break;
                parts.Add(s[(idx + sep.Length)..end]);
                end = idx;
            }
            parts.Add(s[..end]);
            parts.Reverse();
        }
        return BytesList(parts);
    }

    // ---------------------------------------------------------------- lists

    private static int ListIndex(BigInteger i, int len)
    {
        if (i < 0) i += len;
        if (i < 0 || i >= len) throw new StarlarkException($"Index `{i}` is out of bound for a list of length {len}");
        return (int)i;
    }

    private static void RegisterLists()
    {
        var m = ListMethods;

        m["append"] = (_, self, a) => { var x = a.Required("x"); a.Done(); ((StarList)self).Add(x); return null; };
        m["clear"] = (_, self, a) => { a.Done(); ((StarList)self).Clear(); return null; };
        m["extend"] = (_, self, a) =>
        {
            var x = a.Required("x");
            a.Done();
            var l = (StarList)self;
            l.AddRange(Ops.Materialize(x));
            return null;
        };
        m["insert"] = (_, self, a) =>
        {
            var l = (StarList)self;
            var i = a.Int("index");
            var x = a.Required("x");
            a.Done();
            if (i < 0) i += l.Count;
            l.Insert((int)BigInteger.Clamp(i, 0, l.Count), x);
            return null;
        };
        m["pop"] = (_, self, a) =>
        {
            var l = (StarList)self;
            var idx = a.OptInt("index");
            a.Done();
            if (l.Count == 0) throw new StarlarkException("Cannot pop from an empty list");
            int i = idx is { } v ? ListIndex(v, l.Count) : l.Count - 1;
            var result = l[i];
            l.RemoveAt(i);
            return result;
        };
        m["remove"] = (_, self, a) =>
        {
            var l = (StarList)self;
            var x = a.Required("x");
            a.Done();
            for (int i = 0; i < l.Count; i++)
            {
                if (Ops.Equal(l[i], x))
                {
                    l.RemoveAt(i);
                    return null;
                }
            }
            throw new StarlarkException($"Item {Methods.Clip(Repr.Of(x))} not found in list");
        };
        m["index"] = (_, self, a) =>
        {
            var l = (StarList)self;
            var x = a.Required("x");
            var (st, en) = Bounds(a, l.Count);
            a.Done();
            for (int i = st; i < en; i++)
            {
                if (Ops.Equal(l[i], x)) return new BigInteger(i);
            }
            throw new StarlarkException($"Item {Methods.Clip(Repr.Of(x))} not found in list");
        };
    }

    // ---------------------------------------------------------------- dicts

    private static void RegisterDicts()
    {
        var m = DictMethods;

        // Go and the specification take these arguments by position only: D.get(key, default=1) is an error there.
        m["get"] = (_, self, a) =>
        {
            a.PositionalOnly("get");
            var key = a.Required("key");
            var dflt = a.Optional("default");
            a.Done();
            return ((StarDict)self).TryGet(key, out var v) ? v : dflt;
        };
        m["keys"] = (_, self, a) => { a.Done(); return new StarList(((StarDict)self).Keys); };
        m["values"] = (_, self, a) => { a.Done(); return new StarList(((StarDict)self).Values); };
        m["items"] = (_, self, a) =>
        {
            a.Done();
            return new StarList(((StarDict)self).Entries.Select(kv => (object?)new StarTuple([kv.Key, kv.Value])));
        };
        m["clear"] = (_, self, a) => { a.Done(); ((StarDict)self).Clear(); return null; };
        m["pop"] = (_, self, a) =>
        {
            a.PositionalOnly("pop");
            var d = (StarDict)self;
            var key = a.Required("key");
            bool hasDefault = a.Has("default");
            var dflt = a.Optional("default");
            a.Done();
            if (d.Remove(key, out var v)) return v;
            if (hasDefault) return dflt;
            throw new StarlarkException($"Key `{Methods.Clip(Repr.Of(key))}` not found in dictionary");
        };
        m["popitem"] = (_, self, a) =>
        {
            a.Done();
            var d = (StarDict)self;
            if (d.Count == 0) throw new StarlarkException("popitem(): dictionary is empty");
            var first = d.Entries.First();
            d.Remove(first.Key, out var ignored);
            return new StarTuple([first.Key, first.Value]);
        };
        m["setdefault"] = (_, self, a) =>
        {
            a.PositionalOnly("setdefault");
            var d = (StarDict)self;
            var key = a.Required("key");
            var dflt = a.Optional("default");
            a.Done();
            if (d.TryGet(key, out var existing)) return existing;
            d.Set(key, dflt);
            return dflt;
        };
        m["update"] = (_, self, a) =>
        {
            var d = (StarDict)self;
            bool hasPairs = a.Has("pairs") && a.RemainingPositional > 0;
            var pairs = a.Optional("pairs");
            var kw = a.RestKw();
            a.Done(allowKwargs: true);
            // The spec allows None here, but the reference test suites (Go and Rust) reject it.
            if (hasPairs && pairs is null)
            {
                throw new StarlarkException("update(): got NoneType, want iterable or dict (cannot be None)");
            }
            if (pairs is not null)
            {
                if (pairs is StarDict src)
                {
                    foreach (var kv in src.Entries.ToList()) d.Set(kv.Key, kv.Value);
                }
                else
                {
                    foreach (var pair in Ops.Materialize(pairs))
                    {
                        List<object?> kv;
                        try
                        {
                            kv = Ops.Materialize(pair);
                        }
                        catch (StarlarkException)
                        {
                            throw new StarlarkException($"dict update sequence element is not iterable: '{Types.Name(pair)}'");
                        }
                        if (kv.Count != 2) throw new StarlarkException("dict update sequence element has the wrong length (expected 2)");
                        d.Set(kv[0], kv[1]);
                    }
                }
            }
            foreach (var (k, v) in kw) d.Set(k, v);
            return null;
        };
    }

    // ---------------------------------------------------------------- sets

    private static List<object?> Others(ArgReader a)
    {
        var all = new List<object?>();
        foreach (var o in a.Rest())
        {
            foreach (var x in Ops.Materialize(o))
            {
                Hashing.CheckHashable(x);
                all.Add(x);
            }
        }
        return all;
    }

    private static StarSet Copy(StarSet s)
    {
        var r = new StarSet();
        foreach (var x in s.Items) r.Add(x);
        return r;
    }

    private static void RegisterSets()
    {
        var m = SetMethods;

        m["add"] = (_, self, a) => { var x = a.Required("x"); a.Done(); var s = (StarSet)self; if (s.Frozen && s.Contains(x)) return null; s.Add(x); return null; };
        m["clear"] = (_, self, a) => { a.Done(); var s = (StarSet)self; if (s.Frozen && s.Count == 0) return null; s.Clear(); return null; };
        m["discard"] = (_, self, a) => { var x = a.Required("x"); a.Done(); var s = (StarSet)self; if (s.Frozen && !s.Contains(x)) return null; s.Remove(x); return null; };
        m["remove"] = (_, self, a) =>
        {
            var x = a.Required("x");
            a.Done();
            if (!((StarSet)self).Remove(x)) throw new StarlarkException($"Item {Methods.Clip(Repr.Of(x))} not found in set");
            return null;
        };
        m["pop"] = (_, self, a) =>
        {
            a.Done();
            var s = (StarSet)self;
            if (s.Count == 0) throw new StarlarkException("Cannot pop from an empty set");
            return s.Pop();
        };

        m["union"] = (_, self, a) =>
        {
            var r = Copy((StarSet)self);
            foreach (var x in Others(a)) r.Add(x);
            return r;
        };
        m["update"] = (_, self, a) =>
        {
            var s = (StarSet)self;
            foreach (var x in Others(a)) s.Add(x);
            return null;
        };
        m["intersection"] = (_, self, a) =>
        {
            var s = (StarSet)self;
            var r = Copy(s);
            foreach (var o in a.Rest())
            {
                var keep = SetOf(o);
                foreach (var x in r.Items.ToList()) if (!keep.Contains(x)) r.Remove(x);
            }
            return r;
        };
        m["intersection_update"] = (_, self, a) =>
        {
            var s = (StarSet)self;
            var sets = a.Rest().Select(SetOf).ToList();
            foreach (var x in s.Items.ToList())
            {
                if (sets.Any(o => !o.Contains(x))) s.Remove(x);
            }
            return null;
        };
        m["difference"] = (_, self, a) =>
        {
            var r = Copy((StarSet)self);
            foreach (var x in Others(a)) r.Remove(x);
            return r;
        };
        m["difference_update"] = (_, self, a) =>
        {
            var s = (StarSet)self;
            foreach (var x in Others(a)) s.Remove(x);
            return null;
        };
        m["symmetric_difference"] = (_, self, a) =>
        {
            var s = (StarSet)self;
            var other = SetOf(a.Required("x"));
            a.Done();
            var r = new StarSet();
            foreach (var x in s.Items) if (!other.Contains(x)) r.Add(x);
            foreach (var x in other.Items) if (!s.Contains(x)) r.Add(x);
            return r;
        };
        m["symmetric_difference_update"] = (_, self, a) =>
        {
            var s = (StarSet)self;
            var other = SetOf(a.Required("x"));
            a.Done();
            foreach (var x in other.Items.ToList())
            {
                if (s.Contains(x)) s.Remove(x); else s.Add(x);
            }
            return null;
        };
        m["isdisjoint"] = (_, self, a) =>
        {
            var s = (StarSet)self;
            var other = SetOf(a.Required("x"));
            a.Done();
            return !s.Items.Any(other.Contains);
        };
        m["issubset"] = (_, self, a) =>
        {
            var s = (StarSet)self;
            var other = SetOf(a.Required("x"));
            a.Done();
            return s.Items.All(other.Contains);
        };
        m["issuperset"] = (_, self, a) =>
        {
            var s = (StarSet)self;
            var other = SetOf(a.Required("x"));
            a.Done();
            return other.Items.All(s.Contains);
        };
    }

    /// <summary>View any iterable as a set (for membership), checking hashability of every element.</summary>
    public static StarSet SetOf(object? iterable)
    {
        if (iterable is StarSet s) return s;
        var r = new StarSet();
        foreach (var x in Ops.Materialize(iterable)) r.Add(x);
        return r;
    }
}
