using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Scadex.Modules.Modbus;
using Scadex.Sdk.Drivers;
using Scadex.Sdk.Modules;
using Scadex.Sdk.Tags;
using static Scadex.Modules.Modbus.Tests.ModbusTestHelpers;

namespace Scadex.Modules.Modbus.Tests;

/// <summary>The Modbus TCP client and the link that polls with it, against a device in this process.</summary>
public sealed class ModbusLinkTests
{
    private static async Task<ModbusTcpClient> Connected(FakeModbusDevice device, int timeoutMs = 1000)
    {
        var client = new ModbusTcpClient("127.0.0.1", device.Port, TimeSpan.FromMilliseconds(timeoutMs));
        await client.ConnectAsync(CancellationToken.None);
        return client;
    }

    [Fact]
    public async Task The_client_reads_and_writes_every_kind_of_data()
    {
        await using var device = new FakeModbusDevice();
        device.Holding[10] = 0x1234;
        device.Holding[11] = 0xABCD;
        device.Input[3] = 77;
        device.Coils[5] = true;
        device.Discrete[9] = true;
        using var client = await Connected(device);

        Assert.Equal<ushort[]>([0x1234, 0xABCD], await client.ReadRegistersAsync(1, ModbusArea.Holding, 10, 2, default));
        Assert.Equal<ushort[]>([77], await client.ReadRegistersAsync(1, ModbusArea.Input, 3, 1, default));
        Assert.Equal<bool[]>([false, true, false], await client.ReadBitsAsync(1, ModbusArea.Coil, 4, 3, default));
        Assert.True((await client.ReadBitsAsync(1, ModbusArea.Discrete, 9, 1, default))[0]);

        await client.WriteRegisterAsync(1, 20, 4242, default);
        await client.WriteRegistersAsync(1, 30, [1, 2, 3], default);
        await client.WriteCoilAsync(1, 40, true, default);
        Assert.Equal(4242, device.Holding[20]);
        Assert.Equal<ushort[]>([1, 2, 3], device.Holding[30..33]);
        Assert.True(device.Coils[40]);
    }

    [Fact]
    public async Task A_refusal_is_an_answer_and_leaves_the_connection_up()
    {
        await using var device = new FakeModbusDevice();
        device.Refused.Add((ModbusArea.Holding, 7));
        using var client = await Connected(device);

        var refusal = await Assert.ThrowsAsync<ModbusException>(() => client.ReadRegistersAsync(1, ModbusArea.Holding, 5, 4, default));
        Assert.Equal(2, refusal.Code);
        Assert.Contains("Illegal data address", refusal.Message);
        Assert.True(refusal.IsAboutTheRequest);
        Assert.True(client.Connected);
        Assert.Single(await client.ReadRegistersAsync(1, ModbusArea.Holding, 8, 1, default));
    }

    [Fact]
    public async Task A_device_that_stops_answering_ends_the_connection_after_the_timeout()
    {
        await using var device = new FakeModbusDevice();
        using var client = await Connected(device, timeoutMs: 150);
        device.Silent = true;

        var lost = await Assert.ThrowsAsync<ModbusConnectionException>(() => client.ReadRegistersAsync(1, ModbusArea.Holding, 0, 1, default));
        Assert.Contains("did not answer", lost.Message);
        Assert.False(client.Connected);
    }

    [Fact]
    public async Task Connecting_to_nothing_says_so()
    {
        var port = new FakeModbusDevice();
        var closed = port.Port;
        await port.DisposeAsync();
        using var client = new ModbusTcpClient("127.0.0.1", closed, TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAsync<ModbusConnectionException>(() => client.ConnectAsync(default));
    }

    [Fact]
    public async Task A_request_outside_the_protocol_is_refused_before_it_is_sent()
    {
        await using var device = new FakeModbusDevice();
        using var client = await Connected(device);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.ReadRegistersAsync(1, ModbusArea.Holding, 0, 126, default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.ReadRegistersAsync(1, ModbusArea.Holding, 65535, 2, default));
        await Assert.ThrowsAsync<ArgumentException>(() => client.ReadRegistersAsync(1, ModbusArea.Coil, 0, 1, default));
        Assert.Empty(device.Requests);
    }

    [Fact]
    public async Task A_link_publishes_what_its_tags_read_and_only_again_when_it_changes()
    {
        await using var device = new FakeModbusDevice();
        device.Holding[100] = 1500;
        device.Holding[101] = 0x41C8;
        device.Coils[3] = true;
        var tags = new FakeModbusTags();
        var speed = tags.Add("speed", new { area = "holding", address = 100, dataType = "int16" });
        var temperature = tags.Add("temperature", new { area = "holding", address = 101, dataType = "float32", byteOrder = "ABCD" });
        var run = tags.Add("run", new { area = "coil", address = 3 });
        await using var link = new ModbusLink(Config(device.Port), tags, NullLogger.Instance);
        link.Start();

        // Until the link is up a tag says so, as bad: what counts here is the first value that was read.
        Assert.True(await UntilAsync(() => new[] { speed, temperature, run }.All(tag => tags.Latest(tag)?.Quality.Code == ScadexQualityCode.Good)));
        Assert.Equal(Long(1500), tags.Latest(speed)!.Value);
        Assert.Equal(ScadexQualityCode.Good, tags.Latest(speed)!.Quality.Code);
        Assert.Equal(true, tags.Latest(run)!.Value.Value);
        // The float's second word is 0 and it is read next to the int: 0x41C8 then the register after it.
        Assert.Equal(ScadexQualityCode.Good, tags.Latest(temperature)!.Quality.Code);
        Assert.True(link.Connected);
        Assert.Equal(LinkState.Connected, link.State);

        // Many polls later, the unchanged tag was published once as good (and once before the link was up, as bad).
        var polls = device.RequestsFor(3);
        Assert.True(await UntilAsync(() => device.RequestsFor(3) >= polls + 5));
        Assert.Equal(1, tags.PublishedCount(speed, ScadexQualityCode.Good));

        device.Holding[100] = 1600;
        Assert.True(await UntilAsync(() => Equals(tags.Latest(speed)!.Value, Long(1600))));
        Assert.Equal(2, tags.PublishedCount(speed, ScadexQualityCode.Good));
    }

    [Fact]
    public async Task Tags_that_touch_are_read_in_one_request_per_poll()
    {
        await using var device = new FakeModbusDevice();
        var tags = new FakeModbusTags();
        for (var i = 0; i < 20; i++) tags.Add($"t{i}", new { address = i });
        tags.Add("far", new { address = 1000 });
        await using var link = new ModbusLink(Config(device.Port, pollMs: 50), tags, NullLogger.Instance);
        link.Start();

        Assert.True(await UntilAsync(() => device.RequestsFor(3) >= 4));
        Assert.Equal(2, link.RequestCount);
        var first = device.Requests.Where(request => request.Function == 3).Select(request => (request.Address, request.Count)).Distinct().OrderBy(request => request.Address).ToList();
        Assert.Equal([(0, 20), (1000, 1)], first);
    }

    [Fact]
    public async Task A_lost_connection_marks_the_tags_bad_and_a_returning_device_makes_them_good_again()
    {
        var device = new FakeModbusDevice();
        var port = device.Port;
        device.Holding[0] = 5;
        var tags = new FakeModbusTags();
        var id = tags.Add("level", new { address = 0 });
        await using var link = new ModbusLink(Config(port), tags, NullLogger.Instance);
        link.Start();
        Assert.True(await UntilAsync(() => tags.Latest(id)?.Quality.Code == ScadexQualityCode.Good));

        await device.DisposeAsync();
        Assert.True(await UntilAsync(() => tags.Latest(id)?.Quality.Code == ScadexQualityCode.Bad, 8000));
        Assert.Equal(Long(5), tags.Latest(id)!.Value);
        Assert.False(link.Connected);
        Assert.Equal(LinkState.Disconnected, link.State);
        Assert.False(string.IsNullOrEmpty(link.LastError));

        await using var back = new FakeModbusDevice(port);
        back.Holding[0] = 9;
        // The link retries every five seconds.
        Assert.True(await UntilAsync(() => tags.Latest(id)?.Quality.Code == ScadexQualityCode.Good && Equals(tags.Latest(id)!.Value, Long(9)), 15000));
        Assert.Equal(LinkState.Connected, link.State);
        Assert.Null(link.LastError);
    }

    [Fact]
    public async Task A_device_that_hangs_on_a_request_is_treated_as_lost()
    {
        await using var device = new FakeModbusDevice();
        var tags = new FakeModbusTags();
        var id = tags.Add("level", new { address = 0 });
        await using var link = new ModbusLink(Config(device.Port, timeoutMs: 200), tags, NullLogger.Instance);
        link.Start();
        Assert.True(await UntilAsync(() => tags.Latest(id)?.Quality.Code == ScadexQualityCode.Good));

        device.Silent = true;
        Assert.True(await UntilAsync(() => tags.Latest(id)?.Quality.Code == ScadexQualityCode.Bad));
        Assert.Contains("did not answer", link.LastError);
    }

    [Fact]
    public async Task One_wrong_address_does_not_take_its_neighbours_down()
    {
        await using var device = new FakeModbusDevice();
        device.Holding[10] = 10;
        device.Holding[12] = 12;
        device.Refused.Add((ModbusArea.Holding, 11));
        var tags = new FakeModbusTags();
        var a = tags.Add("a", new { address = 10 });
        var b = tags.Add("b", new { address = 11 });
        var c = tags.Add("c", new { address = 12 });
        await using var link = new ModbusLink(Config(device.Port), tags, NullLogger.Instance);
        link.Start();

        // They were read together, refused, then read one at a time.
        Assert.True(await UntilAsync(() => tags.Latest(a)?.Quality.Code == ScadexQualityCode.Good && tags.Latest(c)?.Quality.Code == ScadexQualityCode.Good));
        Assert.Equal(Long(10), tags.Latest(a)!.Value);
        Assert.Equal(Long(12), tags.Latest(c)!.Value);
        Assert.Equal(ScadexQualityCode.Bad, tags.Latest(b)!.Quality.Code);
        Assert.Contains("Illegal data address", tags.Latest(b)!.Quality.Detail);
        Assert.True(link.Connected);
        Assert.Equal(3, link.RequestCount);

        // The refused one is not asked again every poll.
        int Asked() => device.Requests.Count(request => request.Address == 11);
        var asked = Asked();
        await Task.Delay(300);
        Assert.Equal(asked, Asked());
    }

    [Fact]
    public async Task A_tag_whose_binding_cannot_be_read_says_why_and_the_rest_carry_on()
    {
        await using var device = new FakeModbusDevice();
        device.Holding[0] = 3;
        var tags = new FakeModbusTags();
        var good = tags.Add("good", new { address = 0 });
        var bad = tags.Add("bad", new { area = "flash", address = 0 });
        var disabled = tags.Add("off", new { address = 1 }, enabled: false);
        await using var link = new ModbusLink(Config(device.Port), tags, NullLogger.Instance);
        link.Start();

        Assert.True(await UntilAsync(() => tags.Latest(good) is not null && tags.Latest(bad)?.Quality.Detail?.Contains("not a Modbus area") == true));
        Assert.Contains("not a Modbus area", tags.Latest(bad)!.Quality.Detail);
        Assert.Equal(ScadexQualityCode.Bad, tags.Latest(bad)!.Quality.Code);
        Assert.Null(tags.Latest(disabled));
        Assert.Equal(1, link.TagCount);
    }

    [Fact]
    public async Task Tags_added_later_are_picked_up_when_the_bindings_change()
    {
        await using var device = new FakeModbusDevice();
        device.Holding[4] = 44;
        var tags = new FakeModbusTags();
        await using var link = new ModbusLink(Config(device.Port), tags, NullLogger.Instance);
        link.Start();
        Assert.True(await UntilAsync(() => link.Connected));

        var late = tags.Add("late", new { address = 4 });
        await link.RefreshBindingsAsync(default);
        Assert.True(await UntilAsync(() => Equals(tags.Latest(late)?.Value, Long(44))));
        Assert.Equal(1, link.TagCount);
    }

    [Fact]
    public async Task A_value_the_gateway_refused_is_sent_again_on_the_next_poll_though_it_has_not_changed()
    {
        // Change detection must not count a refused value as sent: an unchanged tag would keep its old live value until the heartbeat.
        await using var device = new FakeModbusDevice();
        device.Holding[0] = 7;
        var tags = new FakeModbusTags();
        var goodTries = 0;
        tags.Refuse = (_, quality) => quality.Code == ScadexQualityCode.Good && Interlocked.Increment(ref goodTries) == 1;
        var id = tags.Add("still", new { address = 0 });
        await using var link = new ModbusLink(Config(device.Port), tags, NullLogger.Instance);
        link.Start();

        Assert.True(await UntilAsync(() => tags.PublishedCount(id, ScadexQualityCode.Good) == 1, 3000));
        Assert.Equal(Long(7), tags.Latest(id)!.Value);
        Assert.True(goodTries >= 2);
    }

    [Fact]
    public async Task A_restarted_tag_publishes_its_value_again_though_it_has_not_changed()
    {
        await using var device = new FakeModbusDevice();
        var tags = new FakeModbusTags();
        var id = tags.Add("still", new { address = 0 });
        await using var link = new ModbusLink(Config(device.Port), tags, NullLogger.Instance);
        link.Start();
        Assert.True(await UntilAsync(() => tags.PublishedCount(id, ScadexQualityCode.Good) == 1));

        await link.RefreshBindingsAsync(default, restart: [id]);
        Assert.True(await UntilAsync(() => tags.PublishedCount(id, ScadexQualityCode.Good) == 2));
    }

    [Fact]
    public async Task Writes_encode_for_the_tags_type_and_byte_order()
    {
        await using var device = new FakeModbusDevice();
        var tags = new FakeModbusTags();
        await using var link = new ModbusLink(Config(device.Port, order: ModbusByteOrder.CDAB), tags, NullLogger.Instance);
        link.Start();
        Assert.True(await UntilAsync(() => link.Connected));

        var int32 = Binding(ModbusArea.Holding, 20, ModbusDataType.Int32);
        Assert.True((await link.WriteAsync(int32, Long(0x12345678), default)).Accepted);
        // CDAB: the low word goes first.
        Assert.Equal<ushort[]>([0x5678, 0x1234], device.Holding[20..22]);

        Assert.True((await link.WriteAsync(Binding(ModbusArea.Holding, 30, ModbusDataType.UInt16), Long(65000), default)).Accepted);
        Assert.Equal(65000, device.Holding[30]);
        Assert.Equal(1, device.RequestsFor(6));
        Assert.Equal(1, device.RequestsFor(16));

        Assert.True((await link.WriteAsync(Binding(ModbusArea.Holding, 40, ModbusDataType.Float32, order: ModbusByteOrder.ABCD), ScadexValue.From(25.0), default)).Accepted);
        Assert.Equal<ushort[]>([0x41C8, 0], device.Holding[40..42]);

        Assert.True((await link.WriteAsync(Binding(ModbusArea.Holding, 50, ModbusDataType.String, 3), ScadexValue.From("Pump"), default)).Accepted);
        Assert.Equal<ushort[]>([0x5075, 0x6D70, 0], device.Holding[50..53]);

        Assert.True((await link.WriteAsync(Binding(ModbusArea.Coil, 60, ModbusDataType.Bool), ScadexValue.From(true), default)).Accepted);
        Assert.True(device.Coils[60]);
    }

    [Fact]
    public async Task Writing_one_bit_of_a_register_leaves_the_others_alone()
    {
        await using var device = new FakeModbusDevice();
        device.Holding[7] = 0b0000_0101;
        var tags = new FakeModbusTags();
        await using var link = new ModbusLink(Config(device.Port), tags, NullLogger.Instance);
        link.Start();
        Assert.True(await UntilAsync(() => link.Connected));

        var bit = Binding(ModbusArea.Holding, 7, ModbusDataType.Bool, bit: 4);
        Assert.True((await link.WriteAsync(bit, ScadexValue.From(true), default)).Accepted);
        Assert.Equal(0b0001_0101, device.Holding[7]);
        Assert.True((await link.WriteAsync(Binding(ModbusArea.Holding, 7, ModbusDataType.Bool, bit: 0), ScadexValue.From(false), default)).Accepted);
        Assert.Equal(0b0001_0100, device.Holding[7]);
    }

    [Fact]
    public async Task A_write_that_cannot_happen_is_refused_with_a_reason()
    {
        await using var device = new FakeModbusDevice();
        device.Refused.Add((ModbusArea.Holding, 90));
        var tags = new FakeModbusTags();
        await using var link = new ModbusLink(Config(device.Port), tags, NullLogger.Instance);
        link.Start();
        Assert.True(await UntilAsync(() => link.Connected));

        var input = await link.WriteAsync(Binding(ModbusArea.Input, 1, ModbusDataType.UInt16), Long(1), default);
        Assert.False(input.Accepted);
        Assert.Contains("read-only", input.Error);

        var range = await link.WriteAsync(Binding(ModbusArea.Holding, 1, ModbusDataType.UInt16), Long(70000), default);
        Assert.False(range.Accepted);
        Assert.Contains("70000", range.Error);

        var refused = await link.WriteAsync(Binding(ModbusArea.Holding, 90, ModbusDataType.UInt16), Long(1), default);
        Assert.False(refused.Accepted);
        Assert.Contains("refused the write", refused.Error);
        Assert.Contains("Illegal data address", refused.Error);
    }

    [Fact]
    public async Task A_write_to_a_link_that_is_down_says_the_device_is_not_connected()
    {
        var closed = new FakeModbusDevice();
        var port = closed.Port;
        await closed.DisposeAsync();
        await using var link = new ModbusLink(Config(port), new FakeModbusTags(), NullLogger.Instance);
        link.Start();
        var result = await link.WriteAsync(Binding(ModbusArea.Holding, 1, ModbusDataType.UInt16), Long(1), default);
        Assert.False(result.Accepted);
        Assert.Contains("not connected", result.Error);
    }

    [Fact]
    public async Task The_connection_test_reaches_a_device_and_counts_a_refusal_as_reaching_it()
    {
        await using var device = new FakeModbusDevice();
        var ok = await ModbusLink.TestAsync(Config(device.Port), default);
        Assert.True(ok.Success);
        Assert.Contains("answered unit 1", ok.Message);

        device.AlwaysException = 11;
        var refused = await ModbusLink.TestAsync(Config(device.Port), default);
        Assert.True(refused.Success);
        Assert.Contains("Gateway target device failed to respond", refused.Message);
    }

    [Fact]
    public async Task The_connection_test_of_nothing_fails_with_the_reason()
    {
        var gone = new FakeModbusDevice();
        var port = gone.Port;
        await gone.DisposeAsync();
        var result = await ModbusLink.TestAsync(Config(port), default);
        Assert.False(result.Success);
        Assert.False(string.IsNullOrEmpty(result.Message));
    }

    [Fact]
    public async Task A_stopped_link_closes_its_connection_and_stays_stopped()
    {
        await using var device = new FakeModbusDevice();
        var tags = new FakeModbusTags();
        tags.Add("a", new { address = 0 });
        var link = new ModbusLink(Config(device.Port), tags, NullLogger.Instance);
        link.Start();
        Assert.True(await UntilAsync(() => link.Connected));

        await link.DisposeAsync();
        Assert.Equal(LinkState.Stopped, link.State);
        Assert.False(link.Connected);
        var seen = device.Requests.Count;
        await Task.Delay(150);
        Assert.Equal(seen, device.Requests.Count);
    }
}

/// <summary>The module around the links: a connection's life, what browsing and discovery offer, and what the status says.</summary>
public sealed class ModbusModuleTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "scadex-modbus-" + Guid.NewGuid().ToString("N"));
    private FakeModbusContext _context = null!;
    private ModbusModule _module = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _context = new FakeModbusContext(_directory);
        _module = new ModbusModule();
        return _module.StartAsync(_context, default).AsTask();
    }

    public async Task DisposeAsync()
    {
        await _module.StopAsync(default);
        try { Directory.Delete(_directory, true); } catch { }
    }

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    private async Task<DriverConnection> AddAsync(int port, string name = "Press", bool enabled = true) =>
        await _module.CreateConnectionAsync(new CreateDriverConnection(name, enabled, Json(new { host = "127.0.0.1", port, unitId = 1, pollIntervalMs = 20 })), default);

    [Fact]
    public void The_module_describes_itself_as_a_driver_with_fields_for_connections_and_for_tags()
    {
        Assert.Equal(ScadexModuleKind.Driver, _module.Manifest.Kind);
        Assert.Equal("modbus", _module.Manifest.Technology);
        Assert.Equal("io.scadex.driver.modbus", _module.Manifest.Id);
        var keys = _module.Driver.ConnectionFields.Select(field => field.Key).ToList();
        Assert.Equal(["host", "port", "unitId", "pollIntervalMs", "timeoutMs", "byteOrder", "maxRegistersPerRead", "readGap"], keys);
        Assert.True(_module.Driver.ConnectionFields.Single(field => field.Key == "host").Required);
        Assert.Equal(["area", "address", "dataType", "byteOrder", "length", "bit", "unitId"], _module.Driver.BindingFields.Select(field => field.Key));
        // The descriptor travels as JSON to the dashboard.
        var document = JsonSerializer.SerializeToElement(_module.Driver, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(7, document.GetProperty("bindingFields").GetArrayLength());
        Assert.Equal(["dataType", "byteOrder"], _module.Driver.DiscoverFields.Select(field => field.Key));
        Assert.Equal(2, document.GetProperty("discoverFields").GetArrayLength());
    }

    [Fact]
    public async Task A_connection_is_stored_with_its_settings_and_the_defaults_the_form_leaves_out()
    {
        var added = await _module.CreateConnectionAsync(new CreateDriverConnection("Press", null, Json(new { host = " plc.local ", port = "1502", unitId = "7" })), default);
        Assert.True(added.Enabled);
        Assert.Equal("plc.local", added.Configuration.GetProperty("host").GetString());
        Assert.Equal(1502, added.Configuration.GetProperty("port").GetInt32());
        Assert.Equal(7, added.Configuration.GetProperty("unitId").GetInt32());
        Assert.Equal(1000, added.Configuration.GetProperty("pollIntervalMs").GetInt32());
        Assert.Equal("ABCD", added.Configuration.GetProperty("byteOrder").GetString());

        var updated = await _module.UpdateConnectionAsync(added.Id, new UpdateDriverConnection("Press 2", null, Json(new { byteOrder = "CDAB", pollIntervalMs = 250 })), default);
        Assert.Equal("Press 2", updated!.Name);
        Assert.Equal("plc.local", updated.Configuration.GetProperty("host").GetString());
        Assert.Equal("CDAB", updated.Configuration.GetProperty("byteOrder").GetString());
        Assert.Equal(250, updated.Configuration.GetProperty("pollIntervalMs").GetInt32());
        Assert.Single(await _module.ListConnectionsAsync(default));

        await _module.DeleteConnectionAsync(added.Id, default);
        Assert.Empty(await _module.ListConnectionsAsync(default));
        Assert.Null(await _module.UpdateConnectionAsync(added.Id, new UpdateDriverConnection("x", null, null), default));
    }

    [Theory]
    [InlineData("""{ "host": "" }""", "'host' is required")]
    [InlineData("""{ "host": "tcp://plc" }""", "Leave out the scheme")]
    [InlineData("""{ "host": "plc:502" }""", "Port field")]
    [InlineData("""{ "host": "plc", "port": 0 }""", "1 to 65535")]
    [InlineData("""{ "host": "plc", "unitId": 300 }""", "0 to 255")]
    [InlineData("""{ "host": "plc", "pollIntervalMs": 1 }""", "poll interval")]
    [InlineData("""{ "host": "plc", "timeoutMs": 5 }""", "reply timeout")]
    [InlineData("""{ "host": "plc", "maxRegistersPerRead": 500 }""", "Registers per request")]
    [InlineData("""{ "host": "plc", "byteOrder": "XYZ" }""", "not a byte order")]
    [InlineData("""{ "host": "plc", "port": "many" }""", "whole number")]
    public async Task A_connection_that_could_never_work_is_refused_with_a_sentence(string configuration, string expected)
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await _module.CreateConnectionAsync(new CreateDriverConnection("Bad", true, JsonDocument.Parse(configuration).RootElement), default));
        Assert.Contains(expected, error.Message);
        Assert.Empty(await _module.ListConnectionsAsync(default));
    }

    [Fact]
    public async Task Two_connections_cannot_share_a_name()
    {
        await AddAsync(1, "Press");
        await Assert.ThrowsAsync<ArgumentException>(async () => await AddAsync(2, "press"));
    }

    [Fact]
    public async Task A_connection_runs_its_link_and_the_states_report_it()
    {
        await using var device = new FakeModbusDevice();
        device.Holding[0] = 21;
        var connection = await AddAsync(device.Port);
        var tag = _context.FakeTags.Add("level", new { address = 0 }, instanceId: connection.Id);
        await _module.BindingsChangedAsync([connection.Id], default);

        Assert.True(await UntilAsync(() => _context.FakeTags.Latest(tag)?.Quality.Code == ScadexQualityCode.Good));
        var state = Assert.Single(await _module.GetConnectionStatesAsync(default));
        Assert.True(state.Connected);
        Assert.Equal($"127.0.0.1:{device.Port}", state.Address);
        Assert.Equal(1, state.TagCount);
        Assert.NotNull(state.Details);
        Assert.Contains("messagesPerSecond", state.Details!.Keys);
        Assert.Contains("requests", state.Details.Keys);

        var test = await _module.TestConnectionAsync(connection.Id, default);
        Assert.True(test.Success);
        Assert.Equal("not-found", (await _module.TestConnectionAsync("nope", default)).Status);

        var linked = Assert.Single(await _module.ListLinkedTagsAsync(connection.Id, default));
        Assert.Equal("level", linked.Path);
    }

    [Fact]
    public async Task A_disabled_connection_has_no_link_but_is_still_listed()
    {
        await using var device = new FakeModbusDevice();
        var connection = await AddAsync(device.Port, enabled: false);
        await Task.Delay(100);
        var state = Assert.Single(await _module.GetConnectionStatesAsync(default));
        Assert.False(state.Enabled);
        Assert.False(state.Connected);
        Assert.Empty(device.Requests);
        Assert.Equal(connection.Id, state.Id);
    }

    [Fact]
    public async Task Writing_a_tag_goes_through_the_module_to_the_device()
    {
        await using var device = new FakeModbusDevice();
        var connection = await AddAsync(device.Port);
        var id = _context.FakeTags.Add("setpoint", new { address = 10, dataType = "int32" }, instanceId: connection.Id);
        await _module.BindingsChangedAsync([connection.Id], default);
        Assert.True(await UntilAsync(() => device.Requests.Count > 0));

        var owned = (await _context.FakeTags.ListOwnedAsync(connection.Id, default)).Single();
        var result = await _module.WriteAsync(owned, new TagWriteCommand(id, Long(-5), "tester"), default);
        Assert.True(result.Accepted, result.Error);
        Assert.Equal<ushort[]>([0xFFFF, 0xFFFB], device.Holding[10..12]);

        var broken = _context.FakeTags.Add("broken", new { area = "nope", address = 1 }, instanceId: connection.Id);
        var brokenOwned = (await _context.FakeTags.ListOwnedAsync(connection.Id, default)).Single(tag => tag.Tag.PublicId == broken);
        var refused = await _module.WriteAsync(brokenOwned, new TagWriteCommand(broken, Long(1), "tester"), default);
        Assert.False(refused.Accepted);
        Assert.Contains("not a Modbus area", refused.Error);
    }

    [Fact]
    public async Task Browsing_lists_the_areas_then_ranges_then_what_the_device_holds()
    {
        await using var device = new FakeModbusDevice();
        device.Holding[200] = 0x00FF;
        device.Holding[201] = 7;
        device.Coils[0] = true;
        device.Refused.Add((ModbusArea.Holding, 203));
        var connection = await AddAsync(device.Port);
        Assert.True(await UntilAsync(async () => (await _module.GetConnectionStatesAsync(default)).Single().Connected));

        var root = await _module.BrowseAsync(connection.Id, new DriverBrowseRequest(), default);
        Assert.Equal(["holding", "input", "coil", "discrete"], root.Items.Select(item => item.Id));
        Assert.All(root.Items, item => Assert.True(item.HasChildren));

        var thousands = await _module.BrowseAsync(connection.Id, new DriverBrowseRequest("holding"), default);
        Assert.Equal(66, thousands.Items.Count);
        Assert.Equal("holding:0-999", thousands.Items[0].Id);
        Assert.Equal("holding:65000-65535", thousands.Items[^1].Id);

        var hundreds = await _module.BrowseAsync(connection.Id, new DriverBrowseRequest("holding:0-999"), default);
        Assert.Equal(10, hundreds.Items.Count);
        Assert.Equal("holding:200-299", hundreds.Items[2].Id);

        var page = await _module.BrowseAsync(connection.Id, new DriverBrowseRequest("holding:200-299"), default);
        Assert.Equal("ok", page.Status);
        Assert.Equal(100, page.Items.Count);
        Assert.Equal("holding:200", page.Items[0].Id);
        Assert.Contains("255", page.Items[0].Label);
        Assert.Contains("0x00FF", page.Items[0].Label);
        Assert.Equal("40201", page.Items[0].Metadata!["plc"]);
        Assert.Equal("true", page.Items[1].Metadata!["readable"]);
        Assert.Equal("false", page.Items[3].Metadata!["readable"]);
        Assert.Contains("not readable", page.Items[3].Label);
        Assert.All(page.Items.Where((_, index) => index != 3), item => Assert.Equal("true", item.Metadata!["readable"]));

        var bits = await _module.BrowseAsync(connection.Id, new DriverBrowseRequest("coil:0-99"), default);
        Assert.Contains("on", bits.Items[0].Label);
        Assert.Contains("off", bits.Items[1].Label);
        Assert.Equal("coil", bits.Items[0].Binding.GetProperty("area").GetString());
    }

    [Fact]
    public async Task Browsing_a_device_that_is_not_there_says_so()
    {
        var gone = new FakeModbusDevice();
        var port = gone.Port;
        await gone.DisposeAsync();
        var connection = await AddAsync(port);
        var page = await _module.BrowseAsync(connection.Id, new DriverBrowseRequest("holding:0-99"), default);
        Assert.Equal("unavailable", page.Status);
        Assert.Equal("not-found", (await _module.BrowseAsync("nope", new DriverBrowseRequest(), default)).Status);
        Assert.Equal("error", (await _module.BrowseAsync(connection.Id, new DriverBrowseRequest("wobble:1-2"), default)).Status);
    }

    [Fact]
    public async Task Discovery_turns_addresses_into_tag_proposals_with_a_binding_the_link_can_read()
    {
        var connection = await AddAsync(1);
        var proposals = await _module.DiscoverAsync(connection.Id, new DriverDiscoverRequest(
            ["holding:100", "40201", "input:5:float32", "coil:3", "7@hr9:int32"], "Plant.Press"), default);

        Assert.Equal(["Plant.Press.Holding100", "Plant.Press.Holding200", "Plant.Press.Input5", "Plant.Press.Coil3", "Plant.Press.Holding9"], proposals.Select(proposal => proposal.SuggestedPath));
        Assert.All(proposals, proposal => Assert.Equal("external", proposal.Kind));
        var first = ModbusBinding.Parse(proposals[0].Binding).Binding!;
        Assert.Equal((ModbusArea.Holding, 100, ModbusDataType.UInt16), (first.Area, first.Address, first.DataType));
        Assert.Equal(7, proposals[0].DataType);
        Assert.Equal(200, proposals[1].Binding.GetProperty("address").GetInt32());
        Assert.Equal("float32", proposals[2].Binding.GetProperty("dataType").GetString());
        Assert.Equal(10, proposals[2].DataType);
        Assert.Equal(1, proposals[3].DataType);
        Assert.Equal("bool", proposals[3].Binding.GetProperty("dataType").GetString());
        Assert.Equal(7, proposals[4].Binding.GetProperty("unitId").GetInt32());
    }

    [Fact]
    public async Task Discovery_applies_the_type_and_order_asked_for_to_what_does_not_name_its_own()
    {
        var connection = await AddAsync(1);
        var proposals = await _module.DiscoverAsync(connection.Id, new DriverDiscoverRequest(
            ["holding:0", "holding:2:int16", "coil:1"], null, Json(new { dataType = "float32", byteOrder = "CDAB" })), default);
        Assert.Equal("float32", proposals[0].Binding.GetProperty("dataType").GetString());
        Assert.Equal("CDAB", proposals[0].Binding.GetProperty("byteOrder").GetString());
        Assert.Equal("int16", proposals[1].Binding.GetProperty("dataType").GetString());
        Assert.False(proposals[1].Binding.TryGetProperty("byteOrder", out _));
        Assert.Equal("bool", proposals[2].Binding.GetProperty("dataType").GetString());
        Assert.Equal("Holding0", proposals[0].SuggestedPath);

        var text = await _module.DiscoverAsync(connection.Id, new DriverDiscoverRequest(["holding:10"], null, Json(new { dataType = "string", length = 5 })), default);
        Assert.Equal(5, text[0].Binding.GetProperty("length").GetInt32());
    }

    [Fact]
    public async Task Discovery_refuses_an_address_it_cannot_read_and_says_which()
    {
        var connection = await AddAsync(1);
        var error = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await _module.DiscoverAsync(connection.Id, new DriverDiscoverRequest(["holding:1", "100"], null), default));
        Assert.Contains("'100'", error.Message);
        Assert.Empty(await _module.DiscoverAsync("nope", new DriverDiscoverRequest(["holding:1"], null), default));
    }

    [Fact]
    public void Every_standard_driver_route_and_the_modules_own_are_mapped()
    {
        var routes = new RecordingRoutes();
        _module.MapEndpoints(routes);
        Scadex.Sdk.AspNetCore.Modules.DriverModuleEndpointExtensions.MapStandardDriverEndpoints(routes, _module);
        Assert.True(routes.Has("GET", "/status"));
        Assert.True(routes.Has("GET", "/connections/{id}/read"));
        Assert.True(routes.Has("POST", "/connections/{connectionId}/browse"));
        Assert.True(routes.Has("POST", "/connections/{connectionId}/discover"));
    }

    [Fact]
    public async Task Stopping_the_module_closes_every_link()
    {
        await using var device = new FakeModbusDevice();
        var connection = await AddAsync(device.Port);
        _context.FakeTags.Add("a", new { address = 0 }, instanceId: connection.Id);
        await _module.BindingsChangedAsync([connection.Id], default);
        Assert.True(await UntilAsync(() => device.Requests.Count > 3));

        await _module.StopAsync(default);
        await Task.Delay(100);
        var seen = device.Requests.Count;
        await Task.Delay(200);
        Assert.Equal(seen, device.Requests.Count);
    }

    private static async Task<bool> UntilAsync(Func<Task<bool>> condition, int milliseconds = 5000)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (await condition()) return true;
            await Task.Delay(10);
        }
        return await condition();
    }

    private static Task<bool> UntilAsync(Func<bool> condition, int milliseconds = 5000) => ModbusTestHelpers.UntilAsync(condition, milliseconds);
}
