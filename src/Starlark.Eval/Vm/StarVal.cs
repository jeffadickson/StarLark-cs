using System.Numerics;
using System.Runtime.CompilerServices;
using Starlark.Syntax;

namespace Starlark.Eval.Vm;

/// <summary>
/// A 16-byte tagged Starlark value used on the VM's evaluation stack, local slots, cells, and module globals.
/// Avoids heap boxing for <c>None</c>, <c>bool</c>, 64-bit <c>int</c>, and <c>float</c> (<see cref="double"/>),
/// seamlessly promoting to <see cref="BigInteger"/> on 64-bit overflow and converting to/from plain CLR objects
/// at collection, interop, and host boundaries.
/// </summary>
/// <remarks>
/// <c>default(StarVal)</c> has <see cref="Ref"/> == <c>null</c> and represents an <em>unassigned</em> slot, so
/// newly allocated or cleared slot arrays require no initialization loop.
/// </remarks>
internal readonly struct StarVal
{
    private static readonly object NoneTag = new();
    private static readonly object BoolTag = new();
    private static readonly object Int64Tag = new();
    private static readonly object FloatTag = new();

    private static readonly object TrueBox = true;
    private static readonly object FalseBox = false;

    internal readonly object? Ref;
    internal readonly long Bits;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private StarVal(object? obj, long bits)
    {
        Ref = obj;
        Bits = bits;
    }

    public static StarVal Unassigned => default;
    public static readonly StarVal None = new(NoneTag, 0);
    public static readonly StarVal True = new(BoolTag, 1);
    public static readonly StarVal False = new(BoolTag, 0);
    public static readonly StarVal Zero = new(Int64Tag, 0);
    public static readonly StarVal One = new(Int64Tag, 1);

    public bool IsUnassigned => Ref is null;
    public bool IsNone => ReferenceEquals(Ref, NoneTag);
    public bool IsBool => ReferenceEquals(Ref, BoolTag);
    public bool IsInt64 => ReferenceEquals(Ref, Int64Tag);
    public bool IsFloat => ReferenceEquals(Ref, FloatTag);
    public bool IsRef => Ref is not null && !ReferenceEquals(Ref, NoneTag) && !ReferenceEquals(Ref, BoolTag) && !ReferenceEquals(Ref, Int64Tag) && !ReferenceEquals(Ref, FloatTag);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal FromBool(bool b) => b ? True : False;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal FromInt64(long v) => new(Int64Tag, v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal FromFloat(double d) => new(FloatTag, BitConverter.DoubleToInt64Bits(d));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal FromRef(object obj) => new(obj, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal FromRefTag(object obj, long tag) => new(obj, tag);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double AsFloat() => BitConverter.Int64BitsToDouble(Bits);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal FromObject(object? obj)
    {
        if (obj is null) return None;
        if (obj is bool b) return b ? True : False;
        if (obj is BigInteger bi)
        {
            if (bi >= long.MinValue && bi <= long.MaxValue) return new StarVal(Int64Tag, (long)bi);
            return new StarVal(obj, 0);
        }
        if (obj is double d) return new StarVal(FloatTag, BitConverter.DoubleToInt64Bits(d));
        return new StarVal(obj, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public object? ToObject()
    {
        var r = Ref;
        if (ReferenceEquals(r, Int64Tag)) return Ops.Box(Bits);
        if (ReferenceEquals(r, FloatTag)) return BitConverter.Int64BitsToDouble(Bits);
        if (ReferenceEquals(r, BoolTag)) return Bits != 0 ? TrueBox : FalseBox;
        if (ReferenceEquals(r, NoneTag)) return null;
        return r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Truthy()
    {
        var r = Ref;
        if (ReferenceEquals(r, BoolTag)) return Bits != 0;
        if (ReferenceEquals(r, Int64Tag)) return Bits != 0;
        if (ReferenceEquals(r, NoneTag)) return false;
        if (ReferenceEquals(r, FloatTag)) return BitConverter.Int64BitsToDouble(Bits) != 0.0;
        return Types.Truthy(r);
    }

    // ---------------------------------------------------------------- fast-path arithmetic

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal Add(StarVal a, StarVal b)
    {
        if (ReferenceEquals(a.Ref, Int64Tag) && ReferenceEquals(b.Ref, Int64Tag))
        {
            long sum = unchecked(a.Bits + b.Bits);
            // Signed overflow happens iff both operands have the same sign and the sum has the opposite sign.
            if (((a.Bits ^ sum) & (b.Bits ^ sum)) >= 0) return new StarVal(Int64Tag, sum);
            return FromObject(Ops.CheckedInt((BigInteger)a.Bits + b.Bits, "addition"));
        }
        if (ReferenceEquals(a.Ref, FloatTag))
        {
            if (ReferenceEquals(b.Ref, FloatTag)) return FromFloat(a.AsFloat() + b.AsFloat());
            if (ReferenceEquals(b.Ref, Int64Tag)) return FromFloat(a.AsFloat() + (double)b.Bits);
        }
        else if (ReferenceEquals(a.Ref, Int64Tag) && ReferenceEquals(b.Ref, FloatTag))
        {
            return FromFloat((double)a.Bits + b.AsFloat());
        }
        return AddSlow(a, b);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static StarVal AddSlow(StarVal a, StarVal b) => FromObject(Ops.Binary(BinOp.Add, a.ToObject(), b.ToObject()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal Sub(StarVal a, StarVal b)
    {
        if (ReferenceEquals(a.Ref, Int64Tag) && ReferenceEquals(b.Ref, Int64Tag))
        {
            long diff = unchecked(a.Bits - b.Bits);
            if (((a.Bits ^ b.Bits) & (a.Bits ^ diff)) >= 0) return new StarVal(Int64Tag, diff);
            return FromObject(Ops.CheckedInt((BigInteger)a.Bits - b.Bits, "subtraction"));
        }
        if (ReferenceEquals(a.Ref, FloatTag))
        {
            if (ReferenceEquals(b.Ref, FloatTag)) return FromFloat(a.AsFloat() - b.AsFloat());
            if (ReferenceEquals(b.Ref, Int64Tag)) return FromFloat(a.AsFloat() - (double)b.Bits);
        }
        else if (ReferenceEquals(a.Ref, Int64Tag) && ReferenceEquals(b.Ref, FloatTag))
        {
            return FromFloat((double)a.Bits - b.AsFloat());
        }
        return SubSlow(a, b);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static StarVal SubSlow(StarVal a, StarVal b) => FromObject(Ops.Binary(BinOp.Subtract, a.ToObject(), b.ToObject()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal Mul(StarVal a, StarVal b)
    {
        if (ReferenceEquals(a.Ref, Int64Tag) && ReferenceEquals(b.Ref, Int64Tag))
        {
            // .NET 11 x64 emits a single IMUL/MUL for Math.BigMul(long, long, out long).
            long high = Math.BigMul(a.Bits, b.Bits, out long low);
            if (high == (low >> 63)) return new StarVal(Int64Tag, low);
            return FromObject(Ops.CheckedInt((BigInteger)a.Bits * b.Bits, "multiplication"));
        }
        if (ReferenceEquals(a.Ref, FloatTag))
        {
            if (ReferenceEquals(b.Ref, FloatTag)) return FromFloat(a.AsFloat() * b.AsFloat());
            if (ReferenceEquals(b.Ref, Int64Tag)) return FromFloat(a.AsFloat() * (double)b.Bits);
        }
        else if (ReferenceEquals(a.Ref, Int64Tag) && ReferenceEquals(b.Ref, FloatTag))
        {
            return FromFloat((double)a.Bits * b.AsFloat());
        }
        return MulSlow(a, b);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static StarVal MulSlow(StarVal a, StarVal b) => FromObject(Ops.Binary(BinOp.Multiply, a.ToObject(), b.ToObject()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal Div(StarVal a, StarVal b)
    {
        if (ReferenceEquals(a.Ref, FloatTag))
        {
            if (ReferenceEquals(b.Ref, FloatTag))
            {
                double bv = b.AsFloat();
                if (bv != 0.0) return FromFloat(a.AsFloat() / bv);
            }
            else if (ReferenceEquals(b.Ref, Int64Tag) && b.Bits != 0)
            {
                return FromFloat(a.AsFloat() / (double)b.Bits);
            }
        }
        else if (ReferenceEquals(a.Ref, Int64Tag))
        {
            if (ReferenceEquals(b.Ref, FloatTag))
            {
                double bv = b.AsFloat();
                if (bv != 0.0) return FromFloat((double)a.Bits / bv);
            }
            else if (ReferenceEquals(b.Ref, Int64Tag) && b.Bits != 0)
            {
                return FromFloat((double)a.Bits / (double)b.Bits);
            }
        }
        return DivSlow(a, b);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static StarVal DivSlow(StarVal a, StarVal b) => FromObject(Ops.Binary(BinOp.Divide, a.ToObject(), b.ToObject()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal FloorDiv(StarVal a, StarVal b)
    {
        if (ReferenceEquals(a.Ref, Int64Tag) && ReferenceEquals(b.Ref, Int64Tag))
        {
            long x = a.Bits, y = b.Bits;
            if (y != 0 && !(x == long.MinValue && y == -1))
            {
                long q = x / y;
                long r = x % y;
                if (r != 0 && ((r ^ y) < 0)) q--;
                return new StarVal(Int64Tag, q);
            }
        }
        return FloorDivSlow(a, b);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static StarVal FloorDivSlow(StarVal a, StarVal b) => FromObject(Ops.Binary(BinOp.FloorDivide, a.ToObject(), b.ToObject()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal Mod(StarVal a, StarVal b)
    {
        if (ReferenceEquals(a.Ref, Int64Tag) && ReferenceEquals(b.Ref, Int64Tag))
        {
            long x = a.Bits, y = b.Bits;
            if (y != 0 && !(x == long.MinValue && y == -1))
            {
                long r = x % y;
                if (r != 0 && ((r ^ y) < 0)) r += y;
                return new StarVal(Int64Tag, r);
            }
        }
        return ModSlow(a, b);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static StarVal ModSlow(StarVal a, StarVal b) => FromObject(Ops.Binary(BinOp.Percent, a.ToObject(), b.ToObject()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal BitAnd(StarVal a, StarVal b) =>
        ReferenceEquals(a.Ref, Int64Tag) && ReferenceEquals(b.Ref, Int64Tag)
            ? new StarVal(Int64Tag, a.Bits & b.Bits)
            : FromObject(Ops.Binary(BinOp.BitAnd, a.ToObject(), b.ToObject()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal BitOr(StarVal a, StarVal b) =>
        ReferenceEquals(a.Ref, Int64Tag) && ReferenceEquals(b.Ref, Int64Tag)
            ? new StarVal(Int64Tag, a.Bits | b.Bits)
            : FromObject(Ops.Binary(BinOp.BitOr, a.ToObject(), b.ToObject()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal BitXor(StarVal a, StarVal b) =>
        ReferenceEquals(a.Ref, Int64Tag) && ReferenceEquals(b.Ref, Int64Tag)
            ? new StarVal(Int64Tag, a.Bits ^ b.Bits)
            : FromObject(Ops.Binary(BinOp.BitXor, a.ToObject(), b.ToObject()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal Shl(StarVal a, StarVal b)
    {
        if (ReferenceEquals(a.Ref, Int64Tag) && ReferenceEquals(b.Ref, Int64Tag))
        {
            long x = a.Bits, s = b.Bits;
            if ((ulong)s < 63)
            {
                long shifted = x << (int)s;
                if ((shifted >> (int)s) == x) return new StarVal(Int64Tag, shifted);
            }
        }
        return FromObject(Ops.Binary(BinOp.LeftShift, a.ToObject(), b.ToObject()));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal Shr(StarVal a, StarVal b)
    {
        if (ReferenceEquals(a.Ref, Int64Tag) && ReferenceEquals(b.Ref, Int64Tag) && b.Bits >= 0)
        {
            if (b.Bits >= 63) return new StarVal(Int64Tag, a.Bits < 0 ? -1L : 0L);
            return new StarVal(Int64Tag, a.Bits >> (int)b.Bits);
        }
        return FromObject(Ops.Binary(BinOp.RightShift, a.ToObject(), b.ToObject()));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal Neg(StarVal a)
    {
        if (ReferenceEquals(a.Ref, Int64Tag) && a.Bits != long.MinValue) return new StarVal(Int64Tag, -a.Bits);
        if (ReferenceEquals(a.Ref, FloatTag)) return FromFloat(-a.AsFloat());
        return FromObject(Ops.Negate(a.ToObject()));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal Plus(StarVal a)
    {
        if (ReferenceEquals(a.Ref, Int64Tag) || ReferenceEquals(a.Ref, FloatTag)) return a;
        return FromObject(Ops.Plus(a.ToObject()));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal BitNot(StarVal a) =>
        ReferenceEquals(a.Ref, Int64Tag)
            ? new StarVal(Int64Tag, ~a.Bits)
            : FromObject(Ops.BitNot(a.ToObject()));

    // ---------------------------------------------------------------- equality & comparison

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Equal(StarVal a, StarVal b)
    {
        if (ReferenceEquals(a.Ref, Int64Tag) && ReferenceEquals(b.Ref, Int64Tag)) return a.Bits == b.Bits;
        if (ReferenceEquals(a.Ref, FloatTag) && ReferenceEquals(b.Ref, FloatTag))
        {
            double x = a.AsFloat(), y = b.AsFloat();
            return x == y || (double.IsNaN(x) && double.IsNaN(y));
        }
        if (ReferenceEquals(a.Ref, BoolTag) && ReferenceEquals(b.Ref, BoolTag)) return a.Bits == b.Bits;
        if (ReferenceEquals(a.Ref, NoneTag) && ReferenceEquals(b.Ref, NoneTag)) return true;
        if (a.Ref is string sx && b.Ref is string sy) return sx == sy;
        return Ops.Equal(a.ToObject(), b.ToObject());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Compare(StarVal a, StarVal b, string op)
    {
        if (ReferenceEquals(a.Ref, Int64Tag) && ReferenceEquals(b.Ref, Int64Tag))
        {
            return a.Bits < b.Bits ? -1 : a.Bits > b.Bits ? 1 : 0;
        }
        if (ReferenceEquals(a.Ref, FloatTag) && ReferenceEquals(b.Ref, FloatTag))
        {
            double x = a.AsFloat(), y = b.AsFloat();
            if (x < y) return -1;
            if (x > y) return 1;
            if (x == y) return 0;
            bool xn = double.IsNaN(x), yn = double.IsNaN(y);
            return xn && yn ? 0 : xn ? 1 : -1;
        }
        if (ReferenceEquals(a.Ref, FloatTag) && ReferenceEquals(b.Ref, Int64Tag))
        {
            long y = b.Bits;
            if (y >= -(1L << 53) && y <= (1L << 53))
            {
                double x = a.AsFloat(), yd = y;
                if (x < yd) return -1;
                if (x > yd) return 1;
                if (x == yd) return 0;
                return double.IsNaN(x) ? 1 : 0;
            }
        }
        else if (ReferenceEquals(a.Ref, Int64Tag) && ReferenceEquals(b.Ref, FloatTag))
        {
            long x = a.Bits;
            if (x >= -(1L << 53) && x <= (1L << 53))
            {
                double xd = x, y = b.AsFloat();
                if (xd < y) return -1;
                if (xd > y) return 1;
                if (xd == y) return 0;
                return double.IsNaN(y) ? -1 : 0;
            }
        }
        return Ops.Compare(a.ToObject(), b.ToObject(), op);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal Not(StarVal a) => FromBool(!a.Truthy());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal Eq(StarVal a, StarVal b) => FromBool(Equal(a, b));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal Ne(StarVal a, StarVal b) => FromBool(!Equal(a, b));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal Lt(StarVal a, StarVal b) => FromBool(Compare(a, b, "<") < 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal Le(StarVal a, StarVal b) => FromBool(Compare(a, b, "<=") <= 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal Gt(StarVal a, StarVal b) => FromBool(Compare(a, b, ">") > 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StarVal Ge(StarVal a, StarVal b) => FromBool(Compare(a, b, ">=") >= 0);
}
