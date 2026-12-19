using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Scadex.Modules.Modbus;

/// <summary>
/// Where a tag's value lives on the device, as its binding document says it:
/// <c>{ "area": "holding", "address": 100, "dataType": "float32" }</c>, and optionally <c>unitId</c>, <c>byteOrder</c>,
/// <c>bit</c> (a bit of one register, read as on or off) and <c>length</c> (the registers a text takes).
/// </summary>
/// <param name="Address">As sent on the wire: the first register is 0. A PLC manual's 40001 is address 0 here.</param>
/// <param name="UnitId">The device on the connection to ask, when it isn't the connection's own.</param>
/// <param name="ByteOrder">The layout of a multi-register value, when it isn't the connection's own.</param>
internal sealed record ModbusBinding(
    ModbusArea Area,
    int Address,
    ModbusDataType DataType,
    byte? UnitId = null,
    ModbusByteOrder? ByteOrder = null,
    int Registers = 1,
    int? Bit = null)
{
    public const int MaxTextRegisters = 120;

    /// <summary>How many addresses of its area a read of this tag covers: bits for a bit area, registers for a register one.</summary>
    public int Span => Area.IsBits() ? 1 : Registers;

    /// <summary>The last address a read of this tag covers.</summary>
    public int Last => Address + Span - 1;

    /// <summary>The binding as a document: what the tag editor shows and discovery proposes.</summary>
    public Dictionary<string, object> ToDocument()
    {
        var document = new Dictionary<string, object>
        {
            ["area"] = Area.Wire(),
            ["address"] = Address,
            ["dataType"] = DataType.Wire(),
        };
        if (DataType == ModbusDataType.String) document["length"] = Registers;
        if (Bit is { } bit) document["bit"] = bit;
        if (UnitId is { } unit) document["unitId"] = (int)unit;
        if (ByteOrder is { } order) document["byteOrder"] = order.Wire();
        return document;
    }

    /// <summary>Reads a binding document. The error is a sentence for the person who made the tag, and ends up as the tag's bad quality.</summary>
    public static (ModbusBinding? Binding, string? Error) Parse(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object) return (null, "The tag has no Modbus address.");

        var area = ModbusArea.Holding;
        if (Text(json, "area") is { Length: > 0 } areaText && !ModbusAreas.TryParse(areaText, out area))
            return (null, $"'{areaText}' is not a Modbus area. Use holding, input, coil or discrete.");

        if (!Whole(json, "address", out var address, out var addressError)) return (null, addressError);
        if (address is null) return (null, "The tag has no register address.");
        if (address is < 0 or > 0xFFFF) return (null, $"Address {address} is outside 0 to 65535.");

        var type = area.IsBits() ? ModbusDataType.Bool : ModbusDataType.UInt16;
        if (Text(json, "dataType") is { Length: > 0 } typeText && !ModbusTypes.TryParse(typeText, out type))
            return (null, $"'{typeText}' is not a Modbus data type. Use bool, int16, uint16, int32, uint32, int64, uint64, float32, float64 or string.");

        if (area.IsBits() && type != ModbusDataType.Bool)
            return (null, $"{area.Label()} hold single bits, so the data type is bool, not {type.Wire()}.");

        if (!Whole(json, "bit", out var bit, out var bitError)) return (null, bitError);
        if (bit is not null)
        {
            if (area.IsBits() || type != ModbusDataType.Bool) return (null, "A bit number only applies to a bool read from a register.");
            if (bit is < 0 or > 15) return (null, $"Bit {bit} is outside 0 to 15.");
        }

        if (!Whole(json, "length", out var length, out var lengthError)) return (null, lengthError);
        var registers = type.Registers(length ?? 0);
        if (type == ModbusDataType.String)
        {
            if (length is null) return (null, "A text tag needs a length in registers, two characters each.");
            if (length is < 1 or > MaxTextRegisters) return (null, $"A text tag takes 1 to {MaxTextRegisters} registers, not {length}.");
        }

        if (!Whole(json, "unitId", out var unit, out var unitError)) return (null, unitError);
        if (unit is < 0 or > 255) return (null, $"Unit {unit} is outside 0 to 255.");

        ModbusByteOrder? order = null;
        if (Text(json, "byteOrder") is { Length: > 0 } orderText)
        {
            if (!ModbusTypes.TryParseOrder(orderText, out var parsed)) return (null, $"'{orderText}' is not a byte order. Use ABCD, CDAB, BADC or DCBA.");
            order = parsed;
        }

        var binding = new ModbusBinding(area, address.Value, type, unit is null ? null : (byte)unit.Value, order, registers, bit);
        return binding.Last > 0xFFFF
            ? (null, $"A {type.Wire()} at {address} runs past the last address, 65535.")
            : (binding, null);
    }

    private static string? Text(JsonElement json, string key) =>
        json.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;

    /// <summary>A whole number given as a JSON number or as text, or absent (null). The form sends text until it is told otherwise.</summary>
    private static bool Whole(JsonElement json, string key, out int? value, out string? error)
    {
        value = null;
        error = null;
        if (!json.TryGetProperty(key, out var element) || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return true;
        switch (element.ValueKind)
        {
            case JsonValueKind.Number when element.TryGetInt32(out var number):
                value = number;
                return true;
            case JsonValueKind.String when string.IsNullOrWhiteSpace(element.GetString()):
                return true;
            case JsonValueKind.String when int.TryParse(element.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed):
                value = parsed;
                return true;
            default:
                error = $"'{key}' has to be a whole number.";
                return false;
        }
    }
}

/// <summary>An address as a person writes it: a name for the area and a number, or a number from a PLC manual.</summary>
internal static partial class ModbusAddressText
{
    /// <summary>The place a piece of text names, with the data type and unit it also carried, if any.</summary>
    internal sealed record Place(ModbusArea Area, int Address, ModbusDataType? DataType, byte? UnitId);

    [GeneratedRegex(@"^([a-z_]+)\s*(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex Fused();

    /// <summary>
    /// <c>holding:100</c>, <c>hr100</c>, <c>input:5:float32</c>, <c>3@coil:0</c> (unit 3), or a PLC manual's number: <c>40101</c> is
    /// holding register 100, because a manual counts from 1 and puts the area in the first digit (<c>0</c>, <c>1</c>, <c>3</c>, <c>4</c>;
    /// a six-digit <c>400101</c> reaches past 9999). A bare number under 5 digits isn't taken: it could be either kind of counting.
    /// </summary>
    public static bool TryParse(string? text, out Place? place, out string? error)
    {
        place = null;
        error = null;
        var rest = (text ?? "").Trim();
        byte? unit = null;
        var at = rest.IndexOf('@');
        if (at >= 0)
        {
            if (!byte.TryParse(rest[..at].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedUnit))
            {
                error = $"'{rest[..at]}' is not a unit id (0 to 255).";
                return false;
            }
            unit = parsedUnit;
            rest = rest[(at + 1)..].Trim();
        }

        var parts = rest.Split(':', StringSplitOptions.TrimEntries);
        ModbusDataType? type = null;
        ModbusArea area;
        int address;

        if (parts[0].Length is 5 or 6 && parts[0].All(char.IsAsciiDigit) && "0134".Contains(parts[0][0]))
        {
            area = parts[0][0] switch { '0' => ModbusArea.Coil, '1' => ModbusArea.Discrete, '3' => ModbusArea.Input, _ => ModbusArea.Holding };
            var number = int.Parse(parts[0][1..], CultureInfo.InvariantCulture);
            if (number is < 1 or > 65536)
            {
                error = $"{parts[0]} is outside the {area.Label().ToLowerInvariant()}: a PLC number counts from 1 to 65536 after its first digit.";
                return false;
            }
            address = number - 1;
            if (parts.Length > 2) return Fail(rest, out error);
            if (parts.Length == 2 && !TypeOf(parts[1], out type, out error)) return false;
        }
        else
        {
            string numberText;
            string[] after;
            if (parts.Length >= 2 && ModbusAreas.TryParse(parts[0], out area))
            {
                numberText = parts[1];
                after = parts[2..];
            }
            else if (parts.Length >= 1 && Fused().Match(parts[0]) is { Success: true } fused && ModbusAreas.TryParse(fused.Groups[1].Value, out area))
            {
                numberText = fused.Groups[2].Value;
                after = parts[1..];
            }
            else
            {
                error = $"'{rest}' is not a Modbus address. Write holding:100, input:5 or coil:0, or a PLC number such as 40101.";
                return false;
            }
            if (!int.TryParse(numberText, NumberStyles.None, CultureInfo.InvariantCulture, out address) || address > 0xFFFF)
            {
                error = $"'{numberText}' is not an address from 0 to 65535.";
                return false;
            }
            if (after.Length > 1) return Fail(rest, out error);
            if (after.Length == 1 && !TypeOf(after[0], out type, out error)) return false;
        }

        place = new Place(area, address, type, unit);
        return true;

        static bool Fail(string text, out string? error)
        {
            error = $"'{text}' has too many parts. Write [unit@]area:address[:type].";
            return false;
        }

        static bool TypeOf(string text, out ModbusDataType? type, out string? error)
        {
            error = null;
            if (ModbusTypes.TryParse(text, out var parsed))
            {
                type = parsed;
                return true;
            }
            type = null;
            error = $"'{text}' is not a Modbus data type.";
            return false;
        }
    }

    /// <summary>A PLC manual's number for a place: holding 100 is 40101, and holding 10000 is 410001.</summary>
    public static string PlcNumber(ModbusArea area, int address) =>
        string.Create(CultureInfo.InvariantCulture, $"{area.Prefix()}{address + 1:D4}");
}
