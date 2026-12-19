using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Scadex.Sdk.Tags;

namespace Scadex.Modules.Modbus;

/// <summary>What a run of registers holds.</summary>
internal enum ModbusDataType
{
    /// <summary>A coil or discrete input, or a register read as on when it isn't 0 (or as one of its bits).</summary>
    Bool,
    Int16,
    UInt16,
    Int32,
    UInt32,
    Int64,
    UInt64,
    Float32,
    Float64,
    /// <summary>Text, two characters to a register, up to the first NUL.</summary>
    String,
}

/// <summary>
/// How a value wider than one register lays out its bytes, named by the bytes of the number A (the most significant) to D.
/// The Modbus standard sends the high byte first and says nothing about the order of the words of a 32-bit number, so devices
/// differ: <c>ABCD</c> is the standard layout, <c>CDAB</c> puts the low word first, <c>BADC</c> swaps the bytes in each word, and
/// <c>DCBA</c> is little-endian all the way.
/// </summary>
internal enum ModbusByteOrder
{
    ABCD,
    CDAB,
    BADC,
    DCBA,
}

internal static class ModbusTypes
{
    public static string Wire(this ModbusDataType type) => type switch
    {
        ModbusDataType.Bool => "bool",
        ModbusDataType.Int16 => "int16",
        ModbusDataType.UInt16 => "uint16",
        ModbusDataType.Int32 => "int32",
        ModbusDataType.UInt32 => "uint32",
        ModbusDataType.Int64 => "int64",
        ModbusDataType.UInt64 => "uint64",
        ModbusDataType.Float32 => "float32",
        ModbusDataType.Float64 => "float64",
        ModbusDataType.String => "string",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    public static bool TryParse(string? text, out ModbusDataType type)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "bool" or "boolean" or "bit": type = ModbusDataType.Bool; return true;
            case "int16" or "short" or "int": type = ModbusDataType.Int16; return true;
            case "uint16" or "word" or "ushort" or "uint": type = ModbusDataType.UInt16; return true;
            case "int32" or "dint" or "long": type = ModbusDataType.Int32; return true;
            case "uint32" or "dword" or "ulong" or "udint": type = ModbusDataType.UInt32; return true;
            case "int64" or "lint" or "longlong": type = ModbusDataType.Int64; return true;
            case "uint64" or "lword" or "ulint": type = ModbusDataType.UInt64; return true;
            case "float32" or "float" or "single" or "real": type = ModbusDataType.Float32; return true;
            case "float64" or "double" or "lreal": type = ModbusDataType.Float64; return true;
            case "string" or "text" or "utf8": type = ModbusDataType.String; return true;
            default: type = default; return false;
        }
    }

    /// <summary>The tag data type id the gateway files this under (see the tag editor's list).</summary>
    public static int? TagDataType(this ModbusDataType type) => type switch
    {
        ModbusDataType.Bool => 1,
        ModbusDataType.Int16 or ModbusDataType.Int32 => 6,
        ModbusDataType.UInt16 or ModbusDataType.UInt32 => 7,
        ModbusDataType.Int64 => 8,
        ModbusDataType.UInt64 => 9,
        ModbusDataType.Float32 => 10,
        ModbusDataType.Float64 => 11,
        ModbusDataType.String => 12,
        _ => null,
    };

    /// <summary>Registers one value takes. A string's width is the one the tag chose.</summary>
    public static int Registers(this ModbusDataType type, int stringRegisters = 1) => type switch
    {
        ModbusDataType.Int32 or ModbusDataType.UInt32 or ModbusDataType.Float32 => 2,
        ModbusDataType.Int64 or ModbusDataType.UInt64 or ModbusDataType.Float64 => 4,
        ModbusDataType.String => stringRegisters,
        _ => 1,
    };

    public static string Wire(this ModbusByteOrder order) => order.ToString();

    public static bool TryParseOrder(string? text, out ModbusByteOrder order)
    {
        switch (text?.Trim().ToUpperInvariant())
        {
            case "ABCD" or "BIG" or "BIG-ENDIAN" or "BE": order = ModbusByteOrder.ABCD; return true;
            case "CDAB" or "WORDSWAP" or "WORD-SWAP" or "LITTLE-ENDIAN-WORD": order = ModbusByteOrder.CDAB; return true;
            case "BADC" or "BYTESWAP" or "BYTE-SWAP": order = ModbusByteOrder.BADC; return true;
            case "DCBA" or "LITTLE" or "LITTLE-ENDIAN" or "LE": order = ModbusByteOrder.DCBA; return true;
            default: order = default; return false;
        }
    }
}

/// <summary>Turns the words of a device into tag values and back, for every type and byte order a binding can name.</summary>
internal static class ModbusCodec
{
    /// <summary>
    /// The value in <paramref name="words"/> (as many as the binding's type takes), or a bad quality saying why there is none.
    /// A float that is not a number is bad rather than a value: JSON, trends and alarms have no use for NaN.
    /// </summary>
    public static (ScadexValue Value, ScadexQuality Quality) Decode(ModbusBinding binding, ModbusByteOrder order, ReadOnlySpan<ushort> words)
    {
        switch (binding.DataType)
        {
            case ModbusDataType.Bool:
                var word = Reorder(words[..1], order)[0];
                return (ScadexValue.From(binding.Bit is { } bit ? ((word >> bit) & 1) == 1 : word != 0), ScadexQuality.Good);
            case ModbusDataType.String:
                return (ScadexValue.From(DecodeText(words, order)), ScadexQuality.Good);
        }

        var bytes = ToBytes(words, order);
        switch (binding.DataType)
        {
            case ModbusDataType.Int16: return Good(BinaryPrimitives.ReadInt16BigEndian(bytes));
            case ModbusDataType.UInt16: return Good(BinaryPrimitives.ReadUInt16BigEndian(bytes));
            case ModbusDataType.Int32: return Good(BinaryPrimitives.ReadInt32BigEndian(bytes));
            case ModbusDataType.UInt32: return Good(BinaryPrimitives.ReadUInt32BigEndian(bytes));
            case ModbusDataType.Int64: return Good(BinaryPrimitives.ReadInt64BigEndian(bytes));
            case ModbusDataType.UInt64: return (ScadexValue.From(BinaryPrimitives.ReadUInt64BigEndian(bytes)), ScadexQuality.Good);
            case ModbusDataType.Float32:
            {
                var single = BinaryPrimitives.ReadSingleBigEndian(bytes);
                // The shortest text that reads back as the same float, so 0.1f is 0.1 and not 0.10000000149011612.
                return float.IsFinite(single)
                    ? (ScadexValue.From(double.Parse(single.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)), ScadexQuality.Good)
                    : NotANumber();
            }
            case ModbusDataType.Float64:
            {
                var value = BinaryPrimitives.ReadDoubleBigEndian(bytes);
                return double.IsFinite(value) ? (ScadexValue.From(value), ScadexQuality.Good) : NotANumber();
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(binding), binding.DataType, null);
        }

        static (ScadexValue, ScadexQuality) Good(long value) => (ScadexValue.From(value), ScadexQuality.Good);
        static (ScadexValue, ScadexQuality) NotANumber() => (ScadexValue.Null(), new ScadexQuality(ScadexQualityCode.Bad, "The device sent a value that is not a number."));
    }

    /// <summary>
    /// The words to send for <paramref name="value"/>. Throws <see cref="ArgumentException"/> with a sentence for the person
    /// writing when the value doesn't fit: out of range, not whole, not text where text is needed.
    /// </summary>
    public static ushort[] Encode(ModbusBinding binding, ModbusByteOrder order, ScadexValue value)
    {
        switch (binding.DataType)
        {
            case ModbusDataType.Bool:
                return Reorder([ToBool(value) ? (ushort)1 : (ushort)0], order);
            case ModbusDataType.String:
                return EncodeText(value.Kind == ScadexValueKind.String ? (string)value.Value! : Convert.ToString(value.Value, CultureInfo.InvariantCulture) ?? "", binding.Registers, order);
        }

        var number = ToNumber(value);
        var bytes = new byte[binding.Registers * 2];
        switch (binding.DataType)
        {
            case ModbusDataType.Int16: BinaryPrimitives.WriteInt16BigEndian(bytes, (short)Whole(number, short.MinValue, short.MaxValue, binding.DataType)); break;
            case ModbusDataType.UInt16: BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)Whole(number, ushort.MinValue, ushort.MaxValue, binding.DataType)); break;
            case ModbusDataType.Int32: BinaryPrimitives.WriteInt32BigEndian(bytes, (int)Whole(number, int.MinValue, int.MaxValue, binding.DataType)); break;
            case ModbusDataType.UInt32: BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)Whole(number, uint.MinValue, uint.MaxValue, binding.DataType)); break;
            case ModbusDataType.Int64: BinaryPrimitives.WriteInt64BigEndian(bytes, (long)Whole(number, long.MinValue, long.MaxValue, binding.DataType)); break;
            case ModbusDataType.UInt64: BinaryPrimitives.WriteUInt64BigEndian(bytes, (ulong)Whole(number, ulong.MinValue, ulong.MaxValue, binding.DataType)); break;
            case ModbusDataType.Float32:
            {
                var d = number.AsDouble;
                if (double.IsFinite(d) && Math.Abs(d) > float.MaxValue) throw new ArgumentException($"{Show(number)} is too large for a 32-bit float.");
                BinaryPrimitives.WriteSingleBigEndian(bytes, (float)d);
                break;
            }
            case ModbusDataType.Float64: BinaryPrimitives.WriteDoubleBigEndian(bytes, number.AsDouble); break;
            default: throw new ArgumentOutOfRangeException(nameof(binding), binding.DataType, null);
        }
        return FromBytes(bytes, order);
    }

    public static bool ToBool(ScadexValue value) => value.Kind switch
    {
        ScadexValueKind.Boolean => (bool)value.Value!,
        ScadexValueKind.Int64 or ScadexValueKind.UInt64 or ScadexValueKind.Double => ToNumber(value).AsDouble != 0,
        ScadexValueKind.String when bool.TryParse((string)value.Value!, out var parsed) => parsed,
        ScadexValueKind.String when double.TryParse((string)value.Value!, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) => number != 0,
        _ => throw new ArgumentException($"{Show(value)} is not on or off."),
    };

    /// <summary>The words as the bytes of the number, most significant first, whatever order the device sends them in.</summary>
    public static byte[] ToBytes(ReadOnlySpan<ushort> words, ModbusByteOrder order)
    {
        var count = words.Length;
        var swapWords = order is ModbusByteOrder.CDAB or ModbusByteOrder.DCBA;
        var swapBytes = order is ModbusByteOrder.BADC or ModbusByteOrder.DCBA;
        var bytes = new byte[count * 2];
        for (var i = 0; i < count; i++)
        {
            var word = words[swapWords ? count - 1 - i : i];
            byte high = (byte)(word >> 8), low = (byte)(word & 0xFF);
            bytes[2 * i] = swapBytes ? low : high;
            bytes[2 * i + 1] = swapBytes ? high : low;
        }
        return bytes;
    }

    /// <summary>The inverse of <see cref="ToBytes"/>: swapping words and swapping bytes each undo themselves.</summary>
    public static ushort[] FromBytes(ReadOnlySpan<byte> bytes, ModbusByteOrder order)
    {
        var count = bytes.Length / 2;
        var swapWords = order is ModbusByteOrder.CDAB or ModbusByteOrder.DCBA;
        var swapBytes = order is ModbusByteOrder.BADC or ModbusByteOrder.DCBA;
        var words = new ushort[count];
        for (var i = 0; i < count; i++)
        {
            ushort word = swapBytes
                ? (ushort)((bytes[2 * i + 1] << 8) | bytes[2 * i])
                : (ushort)((bytes[2 * i] << 8) | bytes[2 * i + 1]);
            words[swapWords ? count - 1 - i : i] = word;
        }
        return words;
    }

    /// <summary>One word read as a 16-bit value: only the byte order within it can differ.</summary>
    private static ushort[] Reorder(ReadOnlySpan<ushort> words, ModbusByteOrder order) =>
        FromBytes(ToBytes(words, order), ModbusByteOrder.ABCD);

    private static string DecodeText(ReadOnlySpan<ushort> words, ModbusByteOrder order)
    {
        // Words stay in sequence for text; a device that stores the characters of each word backwards is the byte-swapped orders.
        var swapBytes = order is ModbusByteOrder.BADC or ModbusByteOrder.DCBA;
        var bytes = new byte[words.Length * 2];
        for (var i = 0; i < words.Length; i++)
        {
            bytes[2 * i] = (byte)(swapBytes ? words[i] & 0xFF : words[i] >> 8);
            bytes[2 * i + 1] = (byte)(swapBytes ? words[i] >> 8 : words[i] & 0xFF);
        }
        var end = Array.IndexOf(bytes, (byte)0);
        return Encoding.UTF8.GetString(bytes, 0, end < 0 ? bytes.Length : end).TrimEnd();
    }

    private static ushort[] EncodeText(string text, int registers, ModbusByteOrder order)
    {
        var data = Encoding.UTF8.GetBytes(text);
        if (data.Length > registers * 2)
            throw new ArgumentException($"The text is {data.Length} bytes and the tag holds {registers * 2} ({registers} registers).");
        var swapBytes = order is ModbusByteOrder.BADC or ModbusByteOrder.DCBA;
        var words = new ushort[registers];
        for (var i = 0; i < registers; i++)
        {
            int first = 2 * i < data.Length ? data[2 * i] : 0, second = 2 * i + 1 < data.Length ? data[2 * i + 1] : 0;
            words[i] = (ushort)(swapBytes ? (second << 8) | first : (first << 8) | second);
        }
        return words;
    }

    private readonly record struct Number(bool IsInteger, Int128 Integer, double Double)
    {
        public double AsDouble => IsInteger ? (double)Integer : Double;
    }

    private static Number ToNumber(ScadexValue value) => value.Kind switch
    {
        ScadexValueKind.Int64 => new(true, (long)value.Value!, 0),
        ScadexValueKind.UInt64 => new(true, (ulong)value.Value!, 0),
        ScadexValueKind.Double => new(false, 0, (double)value.Value!),
        ScadexValueKind.Boolean => new(true, (bool)value.Value! ? 1 : 0, 0),
        ScadexValueKind.String when Int128.TryParse((string)value.Value!, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole) => new(true, whole, 0),
        ScadexValueKind.String when double.TryParse((string)value.Value!, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) => new(false, 0, real),
        _ => throw new ArgumentException($"{Show(value)} is not a number."),
    };

    /// <summary>The number as a whole one in range, or the sentence for why not. A fraction is refused rather than rounded: it would change what the person asked for.</summary>
    private static Int128 Whole(Number number, Int128 min, Int128 max, ModbusDataType type)
    {
        Int128 whole;
        if (number.IsInteger) whole = number.Integer;
        else
        {
            if (!double.IsFinite(number.Double) || Math.Floor(number.Double) != number.Double)
                throw new ArgumentException($"{Show(number)} is not a whole number, and this tag holds a {type.Wire()}.");
            // Past the range of any 64-bit type, so it can only be out of range.
            if (Math.Abs(number.Double) > 1.8e19) throw new ArgumentException($"{Show(number)} is outside the range of a {type.Wire()}.");
            whole = (Int128)number.Double;
        }
        if (whole < min || whole > max) throw new ArgumentException($"{Show(number)} is outside the range of a {type.Wire()} ({min} to {max}).");
        return whole;
    }

    private static string Show(Number number) => number.IsInteger ? number.Integer.ToString(CultureInfo.InvariantCulture) : number.Double.ToString("R", CultureInfo.InvariantCulture);

    private static string Show(ScadexValue value) => value.Kind == ScadexValueKind.Null ? "Nothing" : $"'{Convert.ToString(value.Value, CultureInfo.InvariantCulture)}'";
}
