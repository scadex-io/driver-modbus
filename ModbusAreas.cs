namespace Scadex.Modules.Modbus;

/// <summary>The four places a Modbus device keeps data. The first two hold single bits, the others 16-bit words.</summary>
internal enum ModbusArea
{
    /// <summary>Read and write bits (function codes 1, 5, 15). Called 0x in a PLC manual.</summary>
    Coil,
    /// <summary>Read-only bits (function code 2). Called 1x.</summary>
    Discrete,
    /// <summary>Read-only words (function code 4). Called 3x.</summary>
    Input,
    /// <summary>Read and write words (function codes 3, 6, 16). Called 4x.</summary>
    Holding,
}

internal static class ModbusAreas
{
    /// <summary>The words a binding and the API use. They are part of the contract.</summary>
    public static string Wire(this ModbusArea area) => area switch
    {
        ModbusArea.Coil => "coil",
        ModbusArea.Discrete => "discrete",
        ModbusArea.Input => "input",
        ModbusArea.Holding => "holding",
        _ => throw new ArgumentOutOfRangeException(nameof(area), area, null),
    };

    public static string Label(this ModbusArea area) => area switch
    {
        ModbusArea.Coil => "Coils",
        ModbusArea.Discrete => "Discrete inputs",
        ModbusArea.Input => "Input registers",
        ModbusArea.Holding => "Holding registers",
        _ => throw new ArgumentOutOfRangeException(nameof(area), area, null),
    };

    public static bool IsBits(this ModbusArea area) => area is ModbusArea.Coil or ModbusArea.Discrete;

    public static bool IsWritable(this ModbusArea area) => area is ModbusArea.Coil or ModbusArea.Holding;

    /// <summary>The digit a PLC manual puts in front of an address in this area: 0x, 1x, 3x and 4x.</summary>
    public static int Prefix(this ModbusArea area) => area switch
    {
        ModbusArea.Coil => 0,
        ModbusArea.Discrete => 1,
        ModbusArea.Input => 3,
        _ => 4,
    };

    public static bool TryParse(string? text, out ModbusArea area)
    {
        switch (text?.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_'))
        {
            case "coil" or "coils" or "c" or "co" or "0x" or "output_coils":
                area = ModbusArea.Coil; return true;
            case "discrete" or "discrete_input" or "discrete_inputs" or "di" or "d" or "1x" or "contacts":
                area = ModbusArea.Discrete; return true;
            case "input" or "inputs" or "input_register" or "input_registers" or "ir" or "i" or "3x":
                area = ModbusArea.Input; return true;
            case "holding" or "holding_register" or "holding_registers" or "hr" or "h" or "4x":
                area = ModbusArea.Holding; return true;
            default:
                area = default; return false;
        }
    }
}
