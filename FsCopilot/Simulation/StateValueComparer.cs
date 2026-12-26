namespace FsCopilot.Simulation;

using System.Globalization;

/// <summary>
/// Provides type-tolerant equality, binary serialization, and deterministic state hashing
/// across SimConnect/WASM heterogeneous CLR types (float, double, int, bool, string, etc.).
/// </summary>
public static class StateValueComparer
{
    public const double DefaultEpsilon = 1e-4;

    public static bool TryToDouble(object? value, out double result)
    {
        switch (value)
        {
            case double d:
                result = d;
                return true;
            case float f:
                result = f;
                return true;
            case int i:
                result = i;
                return true;
            case uint ui:
                result = ui;
                return true;
            case long l:
                result = l;
                return true;
            case ulong ul:
                result = ul;
                return true;
            case short s:
                result = s;
                return true;
            case ushort us:
                result = us;
                return true;
            case byte b:
                result = b;
                return true;
            case sbyte sb:
                result = sb;
                return true;
            case decimal m:
                result = (double)m;
                return true;
            case bool bo:
                result = bo ? 1.0 : 0.0;
                return true;
            default:
                result = 0.0;
                return false;
        }
    }

    public static bool AreEqual(object? a, object? b, double epsilon = DefaultEpsilon)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        if (TryToDouble(a, out var da) && TryToDouble(b, out var db))
        {
            if (double.IsNaN(da) && double.IsNaN(db)) return true;
            if (double.IsNaN(da) || double.IsNaN(db)) return false;
            if (double.IsInfinity(da) || double.IsInfinity(db)) return da.Equals(db);
            return Math.Abs(da - db) <= Math.Max(0.0, epsilon);
        }

        if (a is string sa && b is string sb)
            return string.Equals(sa, sb, StringComparison.Ordinal);

        return a.Equals(b);
    }

    public static void WriteValue(BinaryWriter bw, object value)
    {
        var type = Type.GetTypeCode(value.GetType());
        bw.Write((byte)type);
        switch (type)
        {
            case TypeCode.String: bw.Write((string)value); break;
            case TypeCode.Int32: bw.Write((int)value); break;
            case TypeCode.Int64: bw.Write((long)value); break;
            case TypeCode.Double: bw.Write((double)value); break;
            case TypeCode.Single: bw.Write((float)value); break;
            case TypeCode.Boolean: bw.Write((bool)value); break;
            case TypeCode.Int16: bw.Write((short)value); break;
            case TypeCode.UInt16: bw.Write((ushort)value); break;
            case TypeCode.UInt32: bw.Write((uint)value); break;
            case TypeCode.UInt64: bw.Write((ulong)value); break;
            case TypeCode.Decimal: bw.Write((decimal)value); break;
            case TypeCode.SByte: bw.Write((sbyte)value); break;
            case TypeCode.Byte: bw.Write((byte)value); break;
            case TypeCode.DateTime: bw.Write(((DateTime)value).ToBinary()); break;
            default: throw new NotSupportedException($"Value type '{value.GetType().FullName}' is not supported by codec");
        }
    }

    public static object ReadValue(BinaryReader br)
    {
        var t = (TypeCode)br.ReadByte();
        return t switch
        {
            TypeCode.String => br.ReadString(),
            TypeCode.Int32 => br.ReadInt32(),
            TypeCode.Int64 => br.ReadInt64(),
            TypeCode.Double => br.ReadDouble(),
            TypeCode.Single => br.ReadSingle(),
            TypeCode.Boolean => br.ReadBoolean(),
            TypeCode.Int16 => br.ReadInt16(),
            TypeCode.UInt16 => br.ReadUInt16(),
            TypeCode.UInt32 => br.ReadUInt32(),
            TypeCode.UInt64 => br.ReadUInt64(),
            TypeCode.Decimal => br.ReadDecimal(),
            TypeCode.SByte => br.ReadSByte(),
            TypeCode.Byte => br.ReadByte(),
            TypeCode.DateTime => DateTime.FromBinary(br.ReadInt64()),
            _ => throw new NotSupportedException($"Unknown TypeCode={t}")
        };
    }

    /// <summary>
    /// Computes a deterministic 64-bit FNV-1a digest over sorted variable entries.
    /// Numeric values are quantized by epsilon so minor float/double representation
    /// differences hash identically across peers.
    /// </summary>
    public static ulong ComputeDigest(IEnumerable<(string Name, object Value, double Epsilon)> entries)
    {
        const ulong fnvOffsetBasis = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;

        var hash = fnvOffsetBasis;
        foreach (var (name, value, epsilon) in entries.OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            HashString(ref hash, name, fnvPrime);
            HashByte(ref hash, (byte)'=', fnvPrime);

            if (TryToDouble(value, out var d))
            {
                if (double.IsNaN(d))
                {
                    HashString(ref hash, "NaN", fnvPrime);
                }
                else if (double.IsInfinity(d))
                {
                    HashString(ref hash, d > 0 ? "+Inf" : "-Inf", fnvPrime);
                }
                else
                {
                    var eps = epsilon > 0 ? epsilon : DefaultEpsilon;
                    var quantized = (long)Math.Round(d / eps, MidpointRounding.AwayFromZero);
                    HashInt64(ref hash, quantized, fnvPrime);
                }
            }
            else
            {
                HashString(ref hash, Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty, fnvPrime);
            }

            HashByte(ref hash, (byte)';', fnvPrime);
        }

        return hash;
    }

    private static void HashByte(ref ulong hash, byte b, ulong prime)
    {
        hash ^= b;
        hash *= prime;
    }

    private static void HashInt64(ref ulong hash, long v, ulong prime)
    {
        var uv = (ulong)v;
        for (var i = 0; i < 8; i++)
        {
            hash ^= (byte)(uv >> (i * 8));
            hash *= prime;
        }
    }

    private static void HashString(ref ulong hash, string s, ulong prime)
    {
        foreach (var ch in s)
        {
            hash ^= (byte)(ch & 0xFF);
            hash *= prime;
            hash ^= (byte)((ch >> 8) & 0xFF);
            hash *= prime;
        }
    }
}
