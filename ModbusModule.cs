using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Scadex.Sdk.AspNetCore.Modules;
using Scadex.Sdk.Drivers;
using Scadex.Sdk.Modules;
using Scadex.Sdk.Tags;

namespace Scadex.Modules.Modbus;

public sealed class ModbusModule : IScadexDriverModule, IScadexApiModule, IModuleBindingListener, IModuleTagRestartHandler, IModuleWriteHandler, IDriverConnectionStates
{
    public const string ModuleId = "io.scadex.driver.modbus";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string ConnectionPrefix = "connections/";
    /// <summary>Addresses a browse page lists. Reading them takes one request.</summary>
    private const int PageSize = 100;

    private DateTimeOffset? _startedAt;
    private IModuleStateStore? _state;
    private ITagRuntime? _tags;
    private ILogger? _log;
    private readonly ConcurrentDictionary<string, ModbusLink> _links = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _linkGate = new(1, 1);

    private static readonly DriverConfigurationOption[] Areas =
    [
        new("holding", "Holding register (4x)"),
        new("input", "Input register (3x)"),
        new("coil", "Coil (0x)"),
        new("discrete", "Discrete input (1x)"),
    ];

    private static readonly DriverConfigurationOption[] DataTypes =
    [
        new("uint16", "UInt16, one register"),
        new("int16", "Int16, one register"),
        new("uint32", "UInt32, two registers"),
        new("int32", "Int32, two registers"),
        new("float32", "Float32, two registers"),
        new("uint64", "UInt64, four registers"),
        new("int64", "Int64, four registers"),
        new("float64", "Float64, four registers"),
        new("bool", "Boolean (a coil, or a register that isn't 0)"),
        new("string", "Text"),
    ];

    private static readonly DriverConfigurationOption[] ByteOrders =
    [
        new("ABCD", "ABCD, the Modbus standard (big-endian)"),
        new("CDAB", "CDAB, low word first"),
        new("BADC", "BADC, bytes swapped in each word"),
        new("DCBA", "DCBA, little-endian"),
    ];

    private static readonly DriverExperienceDescriptor Experience = new(
        "device",
        "devices",
        [
            new("host", "Host", DriverConfigurationFieldType.Text, true, "Host name or IP address",
                Help: "The device's address or name, without a port: that has its own field."),
            new("port", "Port", DriverConfigurationFieldType.Number, DefaultValue: "502"),
            new("unitId", "Unit id", DriverConfigurationFieldType.Number, DefaultValue: "1",
                Help: "The device address on the link, also called the slave id. A device on its own network address mostly ignores it; a gateway to serial devices uses it to pick one."),
            new("pollIntervalMs", "Poll interval (ms)", DriverConfigurationFieldType.Number, DefaultValue: "1000",
                Help: "How often every tag on this connection is read."),
            new("timeoutMs", "Reply timeout (ms)", DriverConfigurationFieldType.Number, DefaultValue: "3000",
                Help: "How long to wait for the device to answer before treating the link as lost."),
            new("byteOrder", "Word and byte order", DriverConfigurationFieldType.Select, DefaultValue: "ABCD", Options: ByteOrders,
                Help: "How a value of more than one register is laid out. A tag can use its own."),
            new("maxRegistersPerRead", "Registers per request", DriverConfigurationFieldType.Number, DefaultValue: "100",
                Help: "The most registers one request reads. The standard allows 125; lower it for a device that refuses long reads."),
            new("readGap", "Read across gaps of", DriverConfigurationFieldType.Number, DefaultValue: "0",
                Help: "Unused registers to read through to join two tags into one request. 0 reads only tags that touch. Leave at 0 for a device that refuses addresses it doesn't have."),
        ])
    {
        DiscoverFields =
        [
            new("dataType", "Data type", DriverConfigurationFieldType.Select, DefaultValue: "uint16", Options: DataTypes.Where(option => option.Value != "string").ToArray(),
                Help: "What each ticked register holds. Coils and discrete inputs are always booleans, and a type that takes two or four registers starts at the address ticked."),
            new("byteOrder", "Word and byte order", DriverConfigurationFieldType.Select,
                Help: "For values of more than one register. Empty uses the connection's order.", Options: [new("", "Same as the connection"), .. ByteOrders]),
        ],
        BindingFields =
        [
            new("area", "Area", DriverConfigurationFieldType.Select, DefaultValue: "holding", Options: Areas),
            new("address", "Address", DriverConfigurationFieldType.Number, true,
                Help: "Counted from 0, the way it is sent. The register a PLC manual calls 40001 is address 0 in holding registers."),
            new("dataType", "Data type", DriverConfigurationFieldType.Select, DefaultValue: "uint16", Options: DataTypes),
            new("byteOrder", "Word and byte order", DriverConfigurationFieldType.Select,
                Help: "Empty uses the connection's order.", Options: [new("", "Same as the connection"), .. ByteOrders]),
            new("length", "Length (registers)", DriverConfigurationFieldType.Number,
                Help: "For text: how many registers it takes, two characters each."),
            new("bit", "Bit", DriverConfigurationFieldType.Number,
                Help: "For a boolean read from a register: which bit, 0 to 15. Empty reads the register as on when it isn't 0."),
            new("unitId", "Unit id", DriverConfigurationFieldType.Number,
                Help: "Empty asks the connection's unit."),
        ],
    };

    public DriverExperienceDescriptor Driver => Experience;

    public ModuleManifest Manifest { get; } = new(
        ModuleId,
        "Modbus TCP Driver",
        ScadexModuleKind.Driver,
        "Reads and writes Modbus TCP devices: holding and input registers, coils and discrete inputs.",
        ["api", DriverCapabilities.Connections, DriverCapabilities.TestConnection,
            DriverCapabilities.Browse, DriverCapabilities.Discover, DriverCapabilities.Read,
            DriverCapabilities.Write, DriverCapabilities.Subscribe],
        "modbus",
        Experience);

    public async ValueTask StartAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        _state = context.State;
        _tags = context.Tags;
        _log = context.Logger;
        _startedAt = DateTimeOffset.UtcNow;
        foreach (var entry in await State.ListAsync(ConnectionPrefix, cancellationToken))
        {
            // One unusable stored connection must not fault the whole module.
            try { await ApplyConnectionAsync(Deserialize(entry).Id, cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogError(ex, "Could not start Modbus connection {Key}", entry.Key); }
        }
    }

    public async ValueTask StopAsync(CancellationToken cancellationToken)
    {
        await Task.WhenAll(_links.Keys.ToList().Select(RemoveLinkAsync)).WaitAsync(cancellationToken);
        _startedAt = null;
        _state = null;
        _tags = null;
    }

    /// <summary>Brings a connection's running link in line with its stored configuration.</summary>
    private async Task ApplyConnectionAsync(string id, CancellationToken ct)
    {
        await _linkGate.WaitAsync(ct);
        try
        {
            var entry = await State.GetAsync(ConnectionPrefix + id, ct);
            var config = entry is null ? null : Deserialize(entry);
            // A rename doesn't need to drop the connection and mark every tag Bad.
            if (config is { Enabled: true } && _links.TryGetValue(id, out var existing) && existing.Config.SameConnectionAs(config)) return;

            await RemoveLinkAsync(id);
            if (config is not { Enabled: true })
            {
                MarkConnectionBad(id, config is null ? "The connection was deleted." : "The connection is disabled.");
                return;
            }
            var link = new ModbusLink(config, Tags, _log!);
            _links[id] = link;
            link.Start();
        }
        finally
        {
            _linkGate.Release();
        }
    }

    private async Task RemoveLinkAsync(string id)
    {
        if (_links.TryRemove(id, out var link)) await link.DisposeAsync();
    }

    /// <summary>With no link running, nothing else would stop these tags reading as Good. Not awaited: it can be slow.</summary>
    private void MarkConnectionBad(string id, string detail)
    {
        var tags = Tags;
        var log = _log!;
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var group in (await tags.ListOwnedAsync(id)).Where(tag => tag.Tag.Enabled).Chunk(64))
                {
                    await Task.WhenAll(group.Select(async tag =>
                    {
                        var current = await tags.GetCurrentAsync(tag.Tag.PublicId);
                        if (current?.Update.Quality.Code == ScadexQualityCode.Bad) return;
                        await tags.PublishAsync(tag.Tag.PublicId, current?.Update.Value ?? ScadexValue.Null(), new ScadexQuality(ScadexQualityCode.Bad, detail));
                    }));
                }
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Could not mark the tags of Modbus connection {Id} bad", id);
            }
        });
    }

    private async Task SaveAndApplyAsync(ModbusConnectionConfig config, CancellationToken ct)
    {
        config.Validate();
        await State.PutAsync(ConnectionPrefix + config.Id, JsonSerializer.Serialize(config, JsonOptions), ct);
        await ApplyConnectionAsync(config.Id, ct);
    }

    public void MapEndpoints(IModuleEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/status", GetStatus)
            .WithName("status")
            .WithSummary("Get Modbus module status")
            .WithDescription("Reports the live state of each Modbus connection.")
            .Produces(200, "application/json");

        endpoints.MapGet("/connections/{id}/read", ReadRaw)
            .WithName("read-registers")
            .WithSummary("Read raw registers or bits from a device")
            .WithDescription("Query: area (holding, input, coil, discrete), address, count (default 1), unit (default the connection's). Values are as the device holds them, before any data type is applied.")
            .Produces(200, "application/json")
            .Produces(503, "application/problem+json");
    }

    public async ValueTask BindingsChangedAsync(IReadOnlyCollection<string> instanceIds, CancellationToken cancellationToken)
    {
        foreach (var id in instanceIds)
        {
            if (_links.TryGetValue(id, out var link)) await link.RefreshBindingsAsync(cancellationToken);
        }
    }

    public async ValueTask RestartTagsAsync(string instanceId, IReadOnlyCollection<string> tagPublicIds, CancellationToken cancellationToken)
    {
        if (_links.TryGetValue(instanceId, out var link)) await link.RefreshBindingsAsync(cancellationToken, restart: tagPublicIds);
    }

    public async ValueTask<TagWriteResult> WriteAsync(ModuleOwnedTag tag, TagWriteCommand command, CancellationToken cancellationToken)
    {
        var (binding, error) = ModbusBinding.Parse(tag.Binding);
        if (binding is null) return new(false, Error: $"Tag '{tag.Tag.Path}': {error}");
        if (tag.InstanceId is null || !_links.TryGetValue(tag.InstanceId, out var link) || !link.Connected)
            return new(false, Error: "The Modbus device for this tag is not connected.");
        try
        {
            return await link.WriteAsync(binding, command.Value, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(false, Error: ex.Message);
        }
    }

    public async ValueTask<IReadOnlyList<DriverConnection>> ListConnectionsAsync(CancellationToken cancellationToken)
    {
        var entries = await State.ListAsync(ConnectionPrefix, cancellationToken);
        return entries.Select(Deserialize).Select(ToDriverConnection).ToList();
    }

    public async ValueTask<DriverConnection?> GetConnectionAsync(string connectionId, CancellationToken cancellationToken)
    {
        var entry = await State.GetAsync(ConnectionPrefix + connectionId, cancellationToken);
        return entry is null ? null : ToDriverConnection(Deserialize(entry));
    }

    public async ValueTask<DriverConnection> CreateConnectionAsync(CreateDriverConnection request, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var config = ModbusConnectionConfig.From(Guid.NewGuid().ToString(), request.Name, request.Enabled ?? true, now, now, request.Configuration, current: null);
        await EnsureUniqueNameAsync(config.Name, null, cancellationToken);
        await SaveAndApplyAsync(config, cancellationToken);
        return ToDriverConnection(config);
    }

    public async ValueTask<DriverConnection?> UpdateConnectionAsync(string connectionId, UpdateDriverConnection request, CancellationToken cancellationToken)
    {
        var entry = await State.GetAsync(ConnectionPrefix + connectionId, cancellationToken);
        if (entry is null) return null;
        var current = Deserialize(entry);
        var updated = ModbusConnectionConfig.From(
            current.Id, request.Name ?? current.Name, request.Enabled ?? current.Enabled, current.CreatedAt, DateTimeOffset.UtcNow,
            request.Configuration ?? default, current);
        await EnsureUniqueNameAsync(updated.Name, connectionId, cancellationToken);
        await SaveAndApplyAsync(updated, cancellationToken);
        return ToDriverConnection(updated);
    }

    public async ValueTask DeleteConnectionAsync(string connectionId, CancellationToken cancellationToken)
    {
        await State.DeleteAsync(ConnectionPrefix + connectionId, cancellationToken);
        await ApplyConnectionAsync(connectionId, cancellationToken);
    }

    public async ValueTask<DriverConnectionTestResult> TestConnectionAsync(string connectionId, CancellationToken cancellationToken)
    {
        var entry = await State.GetAsync(ConnectionPrefix + connectionId, cancellationToken);
        if (entry is null) return new(false, "not-found", "Connection not found.");
        var (success, message, latency) = await ModbusLink.TestAsync(Deserialize(entry), cancellationToken);
        return success ? new(true, "ok", message, latency) : new(false, "unreachable", message, latency);
    }

    public async ValueTask<IReadOnlyList<DriverLinkedTag>> ListLinkedTagsAsync(string connectionId, CancellationToken cancellationToken)
    {
        var tags = await Tags.ListOwnedAsync(connectionId, cancellationToken);
        return tags.Select(tag => new DriverLinkedTag(
            tag.Tag.PublicId,
            tag.Tag.Path,
            tag.Tag.DisplayName ?? tag.Tag.Path.Split('.').Last(),
            tag.Tag.Enabled,
            tag.Binding)).ToList();
    }

    /// <summary>
    /// A device has no tree of its own, so this one is made of the four areas, then ranges of addresses (a thousand, then a
    /// hundred), then the addresses themselves with what the device holds there right now. An address the device refuses is
    /// listed as not readable: this is how to find out where a device keeps its data.
    /// </summary>
    public async ValueTask<DriverBrowseResult> BrowseAsync(string connectionId, DriverBrowseRequest request, CancellationToken cancellationToken)
    {
        if (await State.GetAsync(ConnectionPrefix + connectionId, cancellationToken) is null)
            return new("not-found", [], "Connection not found.");

        if (string.IsNullOrEmpty(request.ParentId))
        {
            return new("ok", [.. new[] { ModbusArea.Holding, ModbusArea.Input, ModbusArea.Coil, ModbusArea.Discrete }.Select(area =>
                new DriverBrowseItem(area.Wire(), $"{area.Label()} ({area.Prefix()}x)", "folder", true, null, JsonSerializer.SerializeToElement(new { area = area.Wire() }, JsonOptions)))]);
        }

        if (!TryParseRange(request.ParentId, out var area2, out var low, out var high))
            return new("error", [], $"'{request.ParentId}' is not something this device can list.");

        if (high - low + 1 > PageSize)
        {
            var step = high - low + 1 > 1000 ? 1000 : PageSize;
            var items = new List<DriverBrowseItem>();
            for (var start = low; start <= high; start += step)
            {
                var end = Math.Min(high, start + step - 1);
                items.Add(new DriverBrowseItem(
                    $"{area2.Wire()}:{start}-{end}", $"{start} to {end}", "folder", true, null,
                    JsonSerializer.SerializeToElement(new { area = area2.Wire(), from = start, to = end }, JsonOptions)));
            }
            return new("ok", items);
        }

        if (!_links.TryGetValue(connectionId, out var link) || !link.Connected)
            return new("unavailable", [], "The device is not connected.");
        try
        {
            var unit = Deserialize((await State.GetAsync(ConnectionPrefix + connectionId, cancellationToken))!).UnitId;
            var values = await ReadPageAsync(link, unit, area2, low, high - low + 1, cancellationToken);
            return new("ok", values.Select((value, offset) =>
            {
                var address = low + offset;
                var id = $"{area2.Wire()}:{address}";
                var label = value switch
                {
                    null => $"{address}   not readable",
                    _ when area2.IsBits() => $"{address}   {(value.Value == 1 ? "on" : "off")}",
                    _ => $"{address}   {value.Value}   0x{value.Value:X4}",
                };
                return new DriverBrowseItem(
                    id, label, "signal", false, area2.IsBits() ? 1 : 7,
                    JsonSerializer.SerializeToElement(new { area = area2.Wire(), address, dataType = area2.IsBits() ? "bool" : "uint16" }, JsonOptions),
                    new Dictionary<string, string>
                    {
                        ["address"] = address.ToString(CultureInfo.InvariantCulture),
                        ["plc"] = ModbusAddressText.PlcNumber(area2, address),
                        ["readable"] = value is null ? "false" : "true",
                    });
            }).ToList());
        }
        catch (Exception ex) when (ex is ModbusConnectionException or ArgumentException)
        {
            return new("error", [], ex.Message);
        }
    }

    /// <summary>
    /// A hundred addresses, each as the device holds it, or null where it refuses. One request when the device allows it;
    /// when it refuses the whole run, halves of it are tried until the readable parts are found.
    /// </summary>
    private static async Task<List<int?>> ReadPageAsync(ModbusLink link, byte unit, ModbusArea area, int start, int count, CancellationToken ct)
    {
        var result = new int?[count];
        var budget = 48;
        await Fill(start, count);
        return [.. result];

        async Task Fill(int from, int length)
        {
            if (length == 0 || budget-- <= 0) return;
            try
            {
                if (area.IsBits())
                {
                    var bits = await link.ReadBitsAsync(unit, area, from, length, ct);
                    for (var i = 0; i < length; i++) result[from - start + i] = bits[i] ? 1 : 0;
                }
                else
                {
                    var words = await link.ReadWordsAsync(unit, area, from, length, ct);
                    for (var i = 0; i < length; i++) result[from - start + i] = words[i];
                }
            }
            catch (ModbusException) when (length > 1)
            {
                var half = length / 2;
                await Fill(from, half);
                await Fill(from + half, length - half);
            }
            catch (ModbusException)
            {
                // This one address is refused: it stays null.
            }
        }
    }

    private static bool TryParseRange(string id, out ModbusArea area, out int low, out int high)
    {
        low = 0;
        high = 0xFFFF;
        var colon = id.IndexOf(':');
        if (colon < 0) return ModbusAreas.TryParse(id, out area);
        if (!ModbusAreas.TryParse(id[..colon], out area)) return false;
        var span = id[(colon + 1)..].Split('-');
        return span.Length == 2
            && int.TryParse(span[0], NumberStyles.None, CultureInfo.InvariantCulture, out low)
            && int.TryParse(span[1], NumberStyles.None, CultureInfo.InvariantCulture, out high)
            && low <= high && high <= 0xFFFF;
    }

    public async ValueTask<IReadOnlyList<DriverTagProposal>> DiscoverAsync(string connectionId, DriverDiscoverRequest request, CancellationToken cancellationToken)
    {
        if (await State.GetAsync(ConnectionPrefix + connectionId, cancellationToken) is null) return [];
        var options = request.Options is { ValueKind: JsonValueKind.Object } given ? given : default;
        ModbusDataType? chosenType = null;
        if (OptionText(options, "dataType") is { Length: > 0 } typeText)
        {
            if (!ModbusTypes.TryParse(typeText, out var parsedType)) throw new ArgumentException($"'{typeText}' is not a Modbus data type.");
            chosenType = parsedType;
        }
        ModbusByteOrder? chosenOrder = null;
        if (OptionText(options, "byteOrder") is { Length: > 0 } orderText)
        {
            if (!ModbusTypes.TryParseOrder(orderText, out var parsedOrder)) throw new ArgumentException($"'{orderText}' is not a byte order.");
            chosenOrder = parsedOrder;
        }
        var length = int.TryParse(OptionText(options, "length"), NumberStyles.None, CultureInfo.InvariantCulture, out var chosenLength) ? chosenLength : 8;

        var proposals = new List<DriverTagProposal>();
        foreach (var sourceId in request.SourceIds)
        {
            if (!ModbusAddressText.TryParse(sourceId, out var place, out var error)) throw new ArgumentException(error);
            var type = place!.Area.IsBits() ? ModbusDataType.Bool : place.DataType ?? chosenType ?? ModbusDataType.UInt16;
            var binding = new ModbusBinding(
                place.Area, place.Address, type, place.UnitId, type.Registers(1) > 1 || type == ModbusDataType.String ? chosenOrder : null,
                type.Registers(length), null);
            var (valid, problem) = ModbusBinding.Parse(JsonSerializer.SerializeToElement(binding.ToDocument(), JsonOptions));
            if (valid is null) throw new ArgumentException($"{sourceId}: {problem}");
            proposals.Add(new DriverTagProposal(
                sourceId,
                JoinPath(request.TargetPath, $"{AreaName(place.Area)}{place.Address}"),
                "external",
                type.TagDataType(),
                JsonSerializer.SerializeToElement(binding.ToDocument(), JsonOptions)));
        }
        return proposals;
    }

    private static string AreaName(ModbusArea area) => area switch
    {
        ModbusArea.Coil => "Coil",
        ModbusArea.Discrete => "Discrete",
        ModbusArea.Input => "Input",
        _ => "Holding",
    };

    private static string? OptionText(JsonElement options, string key) =>
        options.ValueKind == JsonValueKind.Object && options.TryGetProperty(key, out var value)
            ? value.ValueKind switch { JsonValueKind.String => value.GetString(), JsonValueKind.Number => value.GetRawText(), _ => null }
            : null;

    private static string JoinPath(string? parent, string leaf) =>
        string.IsNullOrWhiteSpace(parent) ? leaf : $"{parent}.{leaf}";

    private async Task EnsureUniqueNameAsync(string name, string? exceptId, CancellationToken ct)
    {
        var entries = await State.ListAsync(ConnectionPrefix, ct);
        if (entries.Select(Deserialize).Any(x => x.Id != exceptId && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"A Modbus connection named '{name}' already exists.");
    }

    private static ModbusConnectionConfig Deserialize(ModuleStateEntry entry) =>
        JsonSerializer.Deserialize<ModbusConnectionConfig>(entry.Json, JsonOptions)
        ?? throw new InvalidOperationException($"Invalid connection state at '{entry.Key}'.");

    private static DriverConnection ToDriverConnection(ModbusConnectionConfig config) => new(
        config.Id,
        config.Name,
        config.Enabled,
        JsonSerializer.SerializeToElement(new
        {
            host = config.Host,
            port = config.Port,
            unitId = (int)config.UnitId,
            pollIntervalMs = config.PollIntervalMs,
            timeoutMs = config.TimeoutMs,
            byteOrder = config.ByteOrder.Wire(),
            maxRegistersPerRead = config.MaxRegistersPerRead,
            readGap = config.ReadGap,
        }, JsonOptions),
        config.CreatedAt,
        config.UpdatedAt);

    private IModuleStateStore State => _state ?? throw new InvalidOperationException("The Modbus module has not started.");

    private ITagRuntime Tags => _tags ?? throw new InvalidOperationException("The Modbus module has not started.");

    /// <summary>Every saved connection, switched off ones too, as the gateway's [system]connection tags show them.</summary>
    public async ValueTask<IReadOnlyList<DriverConnectionState>> GetConnectionStatesAsync(CancellationToken cancellationToken)
    {
        var entries = await State.ListAsync(ConnectionPrefix, cancellationToken);
        return entries.Select(Deserialize).Select(config =>
        {
            _links.TryGetValue(config.Id, out var link);
            Dictionary<string, ScadexValue>? details = null;
            if (link is not null)
            {
                details = link.Meter.Details(link.BoundTagIds, withMessages: true);
                details["requests"] = ScadexValue.From((long)link.RequestCount);
            }
            return new DriverConnectionState(
                config.Id, config.Name, $"{config.Host}:{config.Port}", config.Enabled,
                link?.Connected ?? false, link?.TagCount ?? 0, link?.LastError, details);
        }).ToList();
    }

    private object GetStatus() => new
    {
        moduleId = Manifest.Id,
        running = _startedAt is not null,
        transportEnabled = true,
        startedAt = _startedAt,
        connections = _links.Select(link => new
        {
            id = link.Key,
            connected = link.Value.Connected,
            state = link.Value.State.Wire(),
            stateChangedAt = link.Value.StateChangedAt,
            tagCount = link.Value.TagCount,
            requestCount = link.Value.RequestCount,
            error = link.Value.LastError,
        }),
    };

    private async Task<IResult> ReadRaw(string id, string? area, int? address, int? count, int? unit, CancellationToken ct)
    {
        if (!_links.TryGetValue(id, out var link) || !link.Connected) return Unavailable("The device is not connected.");
        if (!ModbusAreas.TryParse(area ?? "holding", out var parsedArea))
            return Results.Problem(title: "Unknown area", detail: $"'{area}' is not a Modbus area. Use holding, input, coil or discrete.", statusCode: StatusCodes.Status400BadRequest);
        var first = address ?? 0;
        var length = count ?? 1;
        var deviceUnit = unit is >= 0 and <= 255 ? (byte)unit.Value : link.Config.UnitId;
        try
        {
            if (parsedArea.IsBits())
            {
                var bits = await link.ReadBitsAsync(deviceUnit, parsedArea, first, length, ct);
                return Results.Ok(new { area = parsedArea.Wire(), address = first, unitId = (int)deviceUnit, values = bits.Select(bit => bit ? 1 : 0) });
            }
            var words = await link.ReadWordsAsync(deviceUnit, parsedArea, first, length, ct);
            return Results.Ok(new { area = parsedArea.Wire(), address = first, unitId = (int)deviceUnit, values = words.Select(word => (int)word) });
        }
        catch (ArgumentOutOfRangeException ex)
        {
            return Results.Problem(title: "Can't read that", detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (ModbusException ex)
        {
            return Results.Problem(title: "The device refused the read", detail: ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        catch (ModbusConnectionException ex)
        {
            return Unavailable(ex.Message);
        }
    }

    private static IResult Unavailable(string? detail) => Results.Problem(
        title: "Modbus device unavailable",
        detail: detail,
        statusCode: StatusCodes.Status503ServiceUnavailable);
}

/// <summary>What a connection is set up as. The same document is stored and (without anything secret: there is nothing) shown.</summary>
internal sealed record ModbusConnectionConfig(
    string Id,
    string Name,
    string Host,
    bool Enabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    int Port = 502,
    byte UnitId = 1,
    int PollIntervalMs = 1000,
    int TimeoutMs = 3000,
    [property: System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<ModbusByteOrder>))]
    ModbusByteOrder ByteOrder = ModbusByteOrder.ABCD,
    int MaxRegistersPerRead = 100,
    int ReadGap = 0)
{
    /// <summary>Whether the link would be the same: a rename or a switch of enabled doesn't need a new one.</summary>
    public bool SameConnectionAs(ModbusConnectionConfig other) =>
        Host == other.Host && Port == other.Port && UnitId == other.UnitId && PollIntervalMs == other.PollIntervalMs
        && TimeoutMs == other.TimeoutMs && ByteOrder == other.ByteOrder && MaxRegistersPerRead == other.MaxRegistersPerRead
        && ReadGap == other.ReadGap;

    /// <summary>Throws <see cref="ArgumentException"/> with a sentence for the person who typed it.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name)) throw new ArgumentException("The connection needs a name.");
        if (string.IsNullOrWhiteSpace(Host)) throw new ArgumentException("Connection configuration field 'host' is required.");
        if (Host.Any(char.IsWhiteSpace) || Host.Contains("://", StringComparison.Ordinal) || Host.Contains('/'))
            throw new ArgumentException("The host is an address or a name. Leave out the scheme, any path and spaces.");
        // An IPv6 address has colons of its own; anything else with one is a host:port that belongs in two fields.
        if (Host.Count(c => c == ':') == 1 && !Host.StartsWith('['))
            throw new ArgumentException("Put the port in the Port field, not after the host.");
        if (Port is < 1 or > 65535) throw new ArgumentException("The port is 1 to 65535.");
        if (PollIntervalMs is < 20 or > 3_600_000) throw new ArgumentException("The poll interval is 20 ms to 1 hour.");
        if (TimeoutMs is < 100 or > 60_000) throw new ArgumentException("The reply timeout is 100 ms to 60 s.");
        if (MaxRegistersPerRead is < 1 or > ModbusTcpClient.MaxReadRegisters) throw new ArgumentException($"Registers per request is 1 to {ModbusTcpClient.MaxReadRegisters}.");
        if (ReadGap is < 0 or > ModbusTcpClient.MaxReadRegisters) throw new ArgumentException($"A gap to read across is 0 to {ModbusTcpClient.MaxReadRegisters}.");
    }

    /// <summary>
    /// A configuration made from the form's fields. Numbers arrive as numbers or as text, depending on the client, and a field
    /// that isn't there keeps what the connection had, or the default for a new one.
    /// </summary>
    public static ModbusConnectionConfig From(
        string id, string name, bool enabled, DateTimeOffset createdAt, DateTimeOffset updatedAt,
        JsonElement configuration, ModbusConnectionConfig? current)
    {
        var host = Text(configuration, "host") ?? current?.Host ?? "";
        var unit = Number(configuration, "unitId") ?? current?.UnitId ?? 1;
        if (unit is < 0 or > 255) throw new ArgumentException("The unit id is 0 to 255.");
        var order = current?.ByteOrder ?? ModbusByteOrder.ABCD;
        if (Text(configuration, "byteOrder") is { Length: > 0 } orderText && !ModbusTypes.TryParseOrder(orderText, out order))
            throw new ArgumentException($"'{orderText}' is not a byte order. Use ABCD, CDAB, BADC or DCBA.");
        return new ModbusConnectionConfig(
            id, name?.Trim() ?? "", host.Trim(), enabled, createdAt, updatedAt,
            Number(configuration, "port") ?? current?.Port ?? 502,
            (byte)unit,
            Number(configuration, "pollIntervalMs") ?? current?.PollIntervalMs ?? 1000,
            Number(configuration, "timeoutMs") ?? current?.TimeoutMs ?? 3000,
            order,
            Number(configuration, "maxRegistersPerRead") ?? current?.MaxRegistersPerRead ?? 100,
            Number(configuration, "readGap") ?? current?.ReadGap ?? 0);
    }

    private static string? Text(JsonElement configuration, string key) =>
        configuration is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static int? Number(JsonElement configuration, string key)
    {
        if (configuration is not { ValueKind: JsonValueKind.Object } value || !value.TryGetProperty(key, out var property)) return null;
        switch (property.ValueKind)
        {
            case JsonValueKind.Number when property.TryGetInt32(out var number): return number;
            case JsonValueKind.String when string.IsNullOrWhiteSpace(property.GetString()): return null;
            case JsonValueKind.String when int.TryParse(property.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed): return parsed;
            case JsonValueKind.Null: return null;
            default: throw new ArgumentException($"'{key}' has to be a whole number.");
        }
    }
}
