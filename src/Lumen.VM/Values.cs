using System.Globalization;
using Lumen.Semantics;

namespace Lumen.VM;

/// <summary>
/// Register value encoding. Integers: sign- or zero-extended into a long (u64 reinterpreted).
/// Floats: bits of a double (f32 values are already rounded to float precision).
/// </summary>
public static class Values
{
    public static Int128 ToInteger(long raw, LumenType type) =>
        type.Signed ? raw : (Int128)unchecked((ulong)raw);

    public static long FromInteger(Int128 value, LumenType type) =>
        type.Signed ? (long)value : unchecked((long)(ulong)value);

    public static double ToDouble(long raw) => BitConverter.Int64BitsToDouble(raw);

    public static long FromDouble(double value, LumenType type) =>
        BitConverter.DoubleToInt64Bits(type == LumenType.F32 ? (double)(float)value : value);

    /// <summary>Shortest round-trip text; finite floats always contain '.' or an exponent (3 prints as 3.0).</summary>
    public static string Format(long raw, LumenType type, IReadOnlyList<string>? strings = null)
    {
        if (type.IsBool)
            return raw != 0 ? "true" : "false";
        if (type.IsString)
            return strings?[(int)raw] ?? throw new InvalidOperationException("String table is required to format a string value.");
        if (!type.IsFloat)
            return ToInteger(raw, type).ToString(CultureInfo.InvariantCulture);

        var value = ToDouble(raw);
        var text = type == LumenType.F32
            ? ((float)value).ToString("R", CultureInfo.InvariantCulture)
            : value.ToString("R", CultureInfo.InvariantCulture);
        return double.IsFinite(value) && text.AsSpan().IndexOfAny('.', 'E') < 0 ? text + ".0" : text;
    }
}
