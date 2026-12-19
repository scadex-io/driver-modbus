using System.Text.Json;
using Scadex.Modules.Modbus;
using Scadex.Sdk.Tags;
using static Scadex.Modules.Modbus.Tests.ModbusTestHelpers;

namespace Scadex.Modules.Modbus.Tests;

/// <summary>What a register means: every data type, in every byte order a device is known to use, and the addresses people write.</summary>
public sealed class ModbusCodecTests
{
    private static ModbusBinding Of(ModbusDataType type, int registers = 0, int? bit = null) => Binding(ModbusArea.Holding, 0, type, registers, bit);

    [Theory]
    // 0x12345678, the number the byte orders are named after: A=12 B=34 C=56 D=78.
    [InlineData("ABCD", 0x1234, 0x5678)]
    [InlineData("CDAB", 0x5678, 0x1234)]
    [InlineData("BADC", 0x3412, 0x7856)]
    [InlineData("DCBA", 0x7856, 0x3412)]
    public void Each_byte_order_lays_the_same_number_out_its_own_way(string name, int first, int second)
    {
        var order = Enum.Parse<ModbusByteOrder>(name);
        ushort[] words = [(ushort)first, (ushort)second];
        Assert.Equal(0x12345678L, ModbusCodec.Decode(Of(ModbusDataType.Int32), order, words).Value.Value);
        Assert.Equal(words, ModbusCodec.Encode(Of(ModbusDataType.Int32), order, ScadexValue.From(0x12345678L)));
    }

    [Theory]
    [InlineData("ABCD")]
    [InlineData("CDAB")]
    [InlineData("BADC")]
    [InlineData("DCBA")]
    public void Every_type_reads_back_what_was_written_in_every_order(string name)
    {
        var order = Enum.Parse<ModbusByteOrder>(name);
        (ModbusDataType Type, ScadexValue Value)[] cases =
        [
            (ModbusDataType.Int16, ScadexValue.From(-12345L)),
            (ModbusDataType.UInt16, ScadexValue.From(65535L)),
            (ModbusDataType.Int32, ScadexValue.From(-2_000_000_000L)),
            (ModbusDataType.UInt32, ScadexValue.From(4_000_000_000L)),
            (ModbusDataType.Int64, ScadexValue.From(long.MinValue)),
            (ModbusDataType.UInt64, ScadexValue.From(ulong.MaxValue)),
            (ModbusDataType.Float32, ScadexValue.From(-12.5)),
            (ModbusDataType.Float64, ScadexValue.From(Math.PI)),
        ];
        foreach (var (type, value) in cases)
        {
            var binding = Of(type);
            var words = ModbusCodec.Encode(binding, order, value);
            Assert.Equal(type.Registers(1), words.Length);
            var (decoded, quality) = ModbusCodec.Decode(binding, order, words);
            Assert.Equal(ScadexQualityCode.Good, quality.Code);
            Assert.Equal(value, decoded);
        }
    }

    [Fact]
    public void A_float_reads_as_the_number_the_device_meant_not_its_binary_neighbour()
    {
        // 0.1f is 0.100000001490116... as a double; the tag should show 0.1.
        var words = ModbusCodec.Encode(Of(ModbusDataType.Float32), ModbusByteOrder.ABCD, ScadexValue.From(0.1));
        Assert.Equal(0.1, (double)ModbusCodec.Decode(Of(ModbusDataType.Float32), ModbusByteOrder.ABCD, words).Value.Value!);
    }

    [Fact]
    public void A_known_float_pattern_decodes_to_its_value()
    {
        // 25.0f is 0x41C80000.
        Assert.Equal(25.0, ModbusCodec.Decode(Of(ModbusDataType.Float32), ModbusByteOrder.ABCD, [0x41C8, 0x0000]).Value.Value);
        Assert.Equal(25.0, ModbusCodec.Decode(Of(ModbusDataType.Float32), ModbusByteOrder.CDAB, [0x0000, 0x41C8]).Value.Value);
    }

    [Fact]
    public void A_float_that_is_not_a_number_is_bad_not_a_value()
    {
        var (value, quality) = ModbusCodec.Decode(Of(ModbusDataType.Float32), ModbusByteOrder.ABCD, [0x7FC0, 0x0000]);
        Assert.Equal(ScadexValueKind.Null, value.Kind);
        Assert.Equal(ScadexQualityCode.Bad, quality.Code);
        Assert.Equal(ScadexQualityCode.Bad, ModbusCodec.Decode(Of(ModbusDataType.Float64), ModbusByteOrder.ABCD, [0x7FF0, 0, 0, 0]).Quality.Code);
    }

    [Fact]
    public void Sixteen_bit_values_are_signed_or_not_as_the_binding_says()
    {
        Assert.Equal(-2L, ModbusCodec.Decode(Of(ModbusDataType.Int16), ModbusByteOrder.ABCD, [0xFFFE]).Value.Value);
        Assert.Equal(65534L, ModbusCodec.Decode(Of(ModbusDataType.UInt16), ModbusByteOrder.ABCD, [0xFFFE]).Value.Value);
        // A byte-swapped device sends the low byte first even for one register.
        Assert.Equal(0x0102L, ModbusCodec.Decode(Of(ModbusDataType.UInt16), ModbusByteOrder.BADC, [0x0201]).Value.Value);
    }

    [Fact]
    public void A_bool_is_one_bit_of_a_register_or_the_register_being_on()
    {
        Assert.Equal(true, ModbusCodec.Decode(Of(ModbusDataType.Bool, bit: 3), ModbusByteOrder.ABCD, [0x0008]).Value.Value);
        Assert.Equal(false, ModbusCodec.Decode(Of(ModbusDataType.Bool, bit: 2), ModbusByteOrder.ABCD, [0x0008]).Value.Value);
        Assert.Equal(true, ModbusCodec.Decode(Of(ModbusDataType.Bool, bit: 15), ModbusByteOrder.ABCD, [0x8000]).Value.Value);
        Assert.Equal(true, ModbusCodec.Decode(Of(ModbusDataType.Bool), ModbusByteOrder.ABCD, [0x0200]).Value.Value);
        Assert.Equal(false, ModbusCodec.Decode(Of(ModbusDataType.Bool), ModbusByteOrder.ABCD, [0]).Value.Value);
    }

    [Fact]
    public void Text_is_two_characters_to_a_register_up_to_the_first_nul()
    {
        var binding = Of(ModbusDataType.String, 4);
        var words = ModbusCodec.Encode(binding, ModbusByteOrder.ABCD, ScadexValue.From("Hello"));
        Assert.Equal<ushort[]>([0x4865, 0x6C6C, 0x6F00, 0x0000], words);
        Assert.Equal("Hello", ModbusCodec.Decode(binding, ModbusByteOrder.ABCD, words).Value.Value);
        // Characters stored backwards within each word.
        var swapped = ModbusCodec.Encode(binding, ModbusByteOrder.BADC, ScadexValue.From("Hello"));
        Assert.Equal<ushort[]>([0x6548, 0x6C6C, 0x006F, 0x0000], swapped);
        Assert.Equal("Hello", ModbusCodec.Decode(binding, ModbusByteOrder.BADC, swapped).Value.Value);
    }

    [Fact]
    public void Writing_what_does_not_fit_says_why()
    {
        var tooBig = Assert.Throws<ArgumentException>(() => ModbusCodec.Encode(Of(ModbusDataType.UInt16), ModbusByteOrder.ABCD, ScadexValue.From(70000L)));
        Assert.Contains("70000", tooBig.Message);
        Assert.Contains("uint16", tooBig.Message);
        Assert.Throws<ArgumentException>(() => ModbusCodec.Encode(Of(ModbusDataType.UInt16), ModbusByteOrder.ABCD, ScadexValue.From(-1L)));
        Assert.Throws<ArgumentException>(() => ModbusCodec.Encode(Of(ModbusDataType.Int16), ModbusByteOrder.ABCD, ScadexValue.From(3.7)));
        Assert.Throws<ArgumentException>(() => ModbusCodec.Encode(Of(ModbusDataType.Int32), ModbusByteOrder.ABCD, ScadexValue.From("abc")));
        Assert.Throws<ArgumentException>(() => ModbusCodec.Encode(Of(ModbusDataType.Float32), ModbusByteOrder.ABCD, ScadexValue.From(1e300)));
        Assert.Throws<ArgumentException>(() => ModbusCodec.Encode(Of(ModbusDataType.Int32), ModbusByteOrder.ABCD, ScadexValue.Null()));
        Assert.Throws<ArgumentException>(() => ModbusCodec.Encode(Of(ModbusDataType.String, 1), ModbusByteOrder.ABCD, ScadexValue.From("far too long")));
    }

    [Fact]
    public void A_whole_number_in_a_double_or_in_text_is_accepted()
    {
        Assert.Equal<ushort[]>([42], ModbusCodec.Encode(Of(ModbusDataType.UInt16), ModbusByteOrder.ABCD, ScadexValue.From(42.0)));
        Assert.Equal<ushort[]>([42], ModbusCodec.Encode(Of(ModbusDataType.UInt16), ModbusByteOrder.ABCD, ScadexValue.From("42")));
        Assert.Equal<ushort[]>([1], ModbusCodec.Encode(Of(ModbusDataType.UInt16), ModbusByteOrder.ABCD, ScadexValue.From(true)));
        Assert.Equal<ushort[]>([0xFFFF], ModbusCodec.Encode(Of(ModbusDataType.Int16), ModbusByteOrder.ABCD, ScadexValue.From(-1L)));
    }

    [Fact]
    public void A_binding_document_is_read_with_defaults_and_refused_with_a_reason()
    {
        static (ModbusBinding? Binding, string? Error) Parse(string json) => ModbusBinding.Parse(JsonDocument.Parse(json).RootElement);

        var plain = Parse("""{ "address": 7 }""").Binding!;
        Assert.Equal((ModbusArea.Holding, 7, ModbusDataType.UInt16), (plain.Area, plain.Address, plain.DataType));

        var coil = Parse("""{ "area": "coil", "address": "12" }""").Binding!;
        Assert.Equal((ModbusArea.Coil, 12, ModbusDataType.Bool), (coil.Area, coil.Address, coil.DataType));

        var typed = Parse("""{ "area": "input", "address": 100, "dataType": "float32", "byteOrder": "CDAB", "unitId": "3" }""").Binding!;
        Assert.Equal((ModbusDataType.Float32, 2, (byte?)3, (ModbusByteOrder?)ModbusByteOrder.CDAB), (typed.DataType, typed.Registers, typed.UnitId, typed.ByteOrder));
        Assert.Equal(101, typed.Last);

        Assert.Contains("no register address", Parse("""{ "area": "holding" }""").Error);
        Assert.Contains("not a Modbus area", Parse("""{ "area": "flash", "address": 1 }""").Error);
        Assert.Contains("not a Modbus data type", Parse("""{ "address": 1, "dataType": "wibble" }""").Error);
        Assert.Contains("single bits", Parse("""{ "area": "coil", "address": 1, "dataType": "int16" }""").Error);
        Assert.Contains("0 to 65535", Parse("""{ "address": 70000 }""").Error);
        Assert.Contains("runs past", Parse("""{ "address": 65535, "dataType": "int32" }""").Error);
        Assert.Contains("0 to 15", Parse("""{ "address": 1, "dataType": "bool", "bit": 16 }""").Error);
        Assert.Contains("only applies to a bool", Parse("""{ "address": 1, "dataType": "int16", "bit": 2 }""").Error);
        Assert.Contains("needs a length", Parse("""{ "address": 1, "dataType": "string" }""").Error);
        Assert.Contains("whole number", Parse("""{ "address": "abc" }""").Error);
        Assert.Contains("no Modbus address", ModbusBinding.Parse(default).Error);
    }

    [Fact]
    public void A_binding_survives_being_written_and_read_again()
    {
        var binding = new ModbusBinding(ModbusArea.Holding, 300, ModbusDataType.String, 4, ModbusByteOrder.BADC, 6, null);
        var again = ModbusBinding.Parse(JsonSerializer.SerializeToElement(binding.ToDocument())).Binding!;
        Assert.Equal(binding, again);
        var bit = new ModbusBinding(ModbusArea.Holding, 5, ModbusDataType.Bool, null, null, 1, 9);
        Assert.Equal(bit, ModbusBinding.Parse(JsonSerializer.SerializeToElement(bit.ToDocument())).Binding);
    }

    [Theory]
    [InlineData("40101", "Holding", 100)]
    [InlineData("400101", "Holding", 100)]
    [InlineData("40001", "Holding", 0)]
    [InlineData("410000", "Holding", 9999)]
    [InlineData("30001", "Input", 0)]
    [InlineData("10005", "Discrete", 4)]
    [InlineData("00001", "Coil", 0)]
    [InlineData("holding:100", "Holding", 100)]
    [InlineData("HR100", "Holding", 100)]
    [InlineData("ir 5", "Input", 5)]
    [InlineData("c0", "Coil", 0)]
    [InlineData("discrete:65535", "Discrete", 65535)]
    public void Addresses_are_taken_the_way_people_write_them(string text, string areaName, int address)
    {
        var area = Enum.Parse<ModbusArea>(areaName);
        Assert.True(ModbusAddressText.TryParse(text, out var place, out var error), error);
        Assert.Equal((area, address), (place!.Area, place.Address));
    }

    [Fact]
    public void An_address_can_carry_a_data_type_and_a_unit()
    {
        Assert.True(ModbusAddressText.TryParse("3@holding:100:float32", out var place, out _));
        Assert.Equal((ModbusArea.Holding, 100, (ModbusDataType?)ModbusDataType.Float32, (byte?)3), (place!.Area, place.Address, place.DataType, place.UnitId));
        Assert.True(ModbusAddressText.TryParse("40101:int32", out var plc, out _));
        Assert.Equal((100, (ModbusDataType?)ModbusDataType.Int32), (plc!.Address, plc.DataType));
    }

    [Theory]
    [InlineData("100")]
    [InlineData("40000")]
    [InlineData("holding:70000")]
    [InlineData("holding:")]
    [InlineData("flash:3")]
    [InlineData("holding:1:wibble")]
    [InlineData("holding:1:int16:extra")]
    [InlineData("999@holding:1")]
    [InlineData("")]
    public void An_address_that_could_mean_two_things_or_nothing_is_refused(string text)
    {
        Assert.False(ModbusAddressText.TryParse(text, out var place, out var error));
        Assert.Null(place);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void A_place_has_the_number_a_plc_manual_gives_it()
    {
        Assert.Equal("40101", ModbusAddressText.PlcNumber(ModbusArea.Holding, 100));
        Assert.Equal("40001", ModbusAddressText.PlcNumber(ModbusArea.Holding, 0));
        Assert.Equal("30001", ModbusAddressText.PlcNumber(ModbusArea.Input, 0));
        Assert.Equal("00001", ModbusAddressText.PlcNumber(ModbusArea.Coil, 0));
        Assert.Equal("410000", ModbusAddressText.PlcNumber(ModbusArea.Holding, 9999));
    }

    [Fact]
    public void Tags_that_touch_are_read_in_one_request_up_to_the_most_a_request_may_carry()
    {
        PlannedTag Tag(string id, int address, ModbusDataType type = ModbusDataType.UInt16, ModbusArea area = ModbusArea.Holding, byte? unit = null) =>
            new(id, Binding(area, address, type, unit: unit));

        var neighbours = ModbusPlanner.Plan([Tag("a", 10), Tag("b", 11), Tag("c", 12, ModbusDataType.Float32)], 1, 100, 0);
        var one = Assert.Single(neighbours);
        Assert.Equal((10, 13, 3), (one.Start, one.End, one.Tags.Count));

        // 100 apart is too far for one 100 register request.
        var far = ModbusPlanner.Plan([Tag("a", 0), Tag("b", 100)], 1, 100, 0);
        Assert.Equal(2, far.Count);
        // ... but a limit of 101 takes both, and a gap of 100 does the same when the limit allows.
        Assert.Single(ModbusPlanner.Plan([Tag("a", 0), Tag("b", 100)], 1, 101, 100));
        Assert.Equal(2, ModbusPlanner.Plan([Tag("a", 0), Tag("b", 100)], 1, 101, 0).Count);

        var limited = ModbusPlanner.Plan(Enumerable.Range(0, 10).Select(i => Tag($"t{i}", i * 10)), 1, 25, 0);
        Assert.All(limited, group => Assert.True(group.Count <= 25));
        Assert.Equal(10, limited.Sum(group => group.Tags.Count));

        // Different areas and different units never share a request.
        Assert.Equal(4, ModbusPlanner.Plan([Tag("a", 1), Tag("b", 2, area: ModbusArea.Input), Tag("c", 3, unit: 9), Tag("d", 4, area: ModbusArea.Coil)], 1, 100, 0).Count);
        // A tag on the connection's own unit and one that names that unit are the same device.
        Assert.Single(ModbusPlanner.Plan([Tag("a", 1), Tag("b", 2, unit: 1)], 1, 100, 0));
    }

    [Fact]
    public void Overlapping_tags_share_registers_and_a_tag_marked_alone_is_read_by_itself()
    {
        PlannedTag Tag(string id, int address, ModbusDataType type = ModbusDataType.UInt16) => new(id, Binding(ModbusArea.Holding, address, type));

        // A float32 at 10 and a uint16 at 11 read the same register twice, which is one request.
        var overlap = Assert.Single(ModbusPlanner.Plan([Tag("a", 10, ModbusDataType.Float32), Tag("b", 11)], 1, 100, 0));
        Assert.Equal((10, 11), (overlap.Start, overlap.End));

        var tags = new[] { Tag("a", 1), Tag("b", 2), Tag("c", 3) };
        var split = ModbusPlanner.Plan(tags, 1, 100, 0, new HashSet<string> { "b" });
        Assert.Equal(3, split.Count);
        Assert.All(split, group => Assert.Single(group.Tags));
    }

    [Fact]
    public void Bits_are_read_in_runs_far_longer_than_registers()
    {
        var coils = Enumerable.Range(0, 1000).Select(i => new PlannedTag($"c{i}", Binding(ModbusArea.Coil, i, ModbusDataType.Bool)));
        var groups = ModbusPlanner.Plan(coils, 1, 100, 0);
        // 100 registers of 16 bits is 1600 bits, so a thousand coils is one request.
        var one = Assert.Single(groups);
        Assert.Equal(1000, one.Count);
        Assert.True(ModbusPlanner.Plan(Enumerable.Range(0, 3000).Select(i => new PlannedTag($"c{i}", Binding(ModbusArea.Coil, i, ModbusDataType.Bool))), 1, 125, 0)
            .All(group => group.Count <= ModbusTcpClient.MaxReadBits));
    }
}
