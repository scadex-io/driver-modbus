using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Scadex.Modules.Modbus;
using Scadex.Sdk.Modules;
using Scadex.Sdk.Tags;

namespace Scadex.Modules.Modbus.Tests;

/// <summary>
/// A Modbus TCP device in the test process: four areas of 65536 addresses, the function codes a client uses, and the ways a real
/// one misbehaves (refusing an address, going quiet, hanging up). It listens on a port of its own, which a test can take away and
/// give back to see a link lost and found again.
/// </summary>
internal sealed class FakeModbusDevice : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<TcpClient, bool> _clients = new();
    private readonly Task _accept;

    public ushort[] Holding { get; } = new ushort[65536];
    public ushort[] Input { get; } = new ushort[65536];
    public bool[] Coils { get; } = new bool[65536];
    public bool[] Discrete { get; } = new bool[65536];

    /// <summary>Addresses that answer "illegal data address", for a request that touches any of them.</summary>
    public HashSet<(ModbusArea Area, int Address)> Refused { get; } = [];

    /// <summary>When set, every request is answered with this exception code.</summary>
    public byte? AlwaysException { get; set; }

    /// <summary>While set the device reads requests and never answers.</summary>
    public volatile bool Silent;

    /// <summary>Requests received, by function code, unit, first address and count.</summary>
    public ConcurrentQueue<(byte Unit, byte Function, int Address, int Count)> Requests { get; } = new();

    public int Port { get; }

    public FakeModbusDevice(int port = 0)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accept = Task.Run(AcceptAsync);
    }

    public int RequestsFor(byte function) => Requests.Count(request => request.Function == function);

    /// <summary>Hangs up on every connected client; the device keeps listening.</summary>
    public void DropClients()
    {
        foreach (var client in _clients.Keys) client.Dispose();
        _clients.Clear();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _clients[client] = true;
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            var stream = client.GetStream();
            var header = new byte[7];
            while (!_stop.IsCancellationRequested)
            {
                await ReadExactAsync(stream, header);
                var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
                var pdu = new byte[length - 1];
                await ReadExactAsync(stream, pdu);
                var unit = header[6];
                var response = Silent ? null : Handle(unit, pdu);
                if (response is null) continue;
                var frame = new byte[7 + response.Length];
                header.AsSpan(0, 4).CopyTo(frame);
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4), (ushort)(response.Length + 1));
                frame[6] = unit;
                response.CopyTo(frame, 7);
                await stream.WriteAsync(frame);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException or OperationCanceledException or InvalidOperationException)
        {
        }
        finally
        {
            _clients.TryRemove(client, out _);
            client.Dispose();
        }
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read));
            if (n == 0) throw new IOException("closed");
            read += n;
        }
    }

    private byte[] Handle(byte unit, byte[] pdu)
    {
        var function = pdu[0];
        var address = pdu.Length >= 5 ? BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(1)) : 0;
        var count = pdu.Length >= 5 ? BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(3)) : 0;
        Requests.Enqueue((unit, function, address, count));
        if (AlwaysException is { } forced) return [(byte)(function | 0x80), forced];

        switch (function)
        {
            case 1 or 2:
            {
                var area = function == 1 ? ModbusArea.Coil : ModbusArea.Discrete;
                if (Touches(area, address, count)) return Exception(function, 2);
                var bank = function == 1 ? Coils : Discrete;
                var bytes = new byte[(count + 7) / 8];
                for (var i = 0; i < count; i++)
                    if (bank[address + i]) bytes[i / 8] |= (byte)(1 << (i % 8));
                return [function, (byte)bytes.Length, .. bytes];
            }
            case 3 or 4:
            {
                var area = function == 3 ? ModbusArea.Holding : ModbusArea.Input;
                if (Touches(area, address, count)) return Exception(function, 2);
                var bank = function == 3 ? Holding : Input;
                var data = new byte[count * 2];
                for (var i = 0; i < count; i++) BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2 * i), bank[address + i]);
                return [function, (byte)data.Length, .. data];
            }
            case 5:
                if (Touches(ModbusArea.Coil, address, 1)) return Exception(function, 2);
                Coils[address] = count == 0xFF00;
                return pdu;
            case 6:
                if (Touches(ModbusArea.Holding, address, 1)) return Exception(function, 2);
                Holding[address] = (ushort)count;
                return pdu;
            case 15:
                if (Touches(ModbusArea.Coil, address, count)) return Exception(function, 2);
                for (var i = 0; i < count; i++) Coils[address + i] = (pdu[6 + i / 8] & (1 << (i % 8))) != 0;
                return pdu[..5];
            case 16:
                if (Touches(ModbusArea.Holding, address, count)) return Exception(function, 2);
                for (var i = 0; i < count; i++) Holding[address + i] = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(6 + 2 * i));
                return pdu[..5];
            default:
                return Exception(function, 1);
        }
    }

    private bool Touches(ModbusArea area, int address, int count)
    {
        for (var i = 0; i < count; i++)
            if (Refused.Contains((area, address + i))) return true;
        return false;
    }

    private static byte[] Exception(byte function, byte code) => [(byte)(function | 0x80), code];

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        DropClients();
        try { await _accept; } catch { }
        _stop.Dispose();
    }
}

/// <summary>A tag runtime for a link: the tags a connection owns, and every value published to them.</summary>
internal sealed class FakeModbusTags : ITagRuntime
{
    private long _next;
    private readonly ConcurrentDictionary<string, ModuleOwnedTag> _owned = new();
    private readonly ConcurrentDictionary<string, TagValueUpdate> _current = new();
    public ConcurrentQueue<(string Tag, ScadexValue Value, ScadexQuality Quality)> Published { get; } = new();

    public string Add(string name, object binding, string instanceId = "device", bool enabled = true)
    {
        var id = $"tag-{name}";
        _owned[id] = new ModuleOwnedTag(
            new TagMetadata((ulong)Interlocked.Increment(ref _next), id, name, "external", enabled, null, null, null, null, ModbusModule.ModuleId, instanceId),
            instanceId,
            JsonSerializer.SerializeToElement(binding));
        return id;
    }

    public void Remove(string id) => _owned.TryRemove(id, out _);

    public ValueTask<IReadOnlyList<ModuleOwnedTag>> ListOwnedAsync(string? instanceId = null, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<ModuleOwnedTag>>(_owned.Values.Where(tag => instanceId is null || tag.InstanceId == instanceId).ToList());

    /// <summary>When it answers true, the publish is refused the way the gateway refuses a batch its event store did not confirm.</summary>
    public Func<string, ScadexQuality, bool>? Refuse { get; set; }

    public ValueTask<TagValueUpdate> PublishAsync(string tagPublicId, ScadexValue value, ScadexQuality quality, DateTimeOffset? sourceTimestamp = null, string? correlationId = null, CancellationToken cancellationToken = default)
    {
        if (Refuse?.Invoke(tagPublicId, quality) == true) throw new InvalidOperationException("The event store did not confirm it in time.");
        Published.Enqueue((tagPublicId, value, quality));
        var update = new TagValueUpdate(1, 1, 1, value, quality, sourceTimestamp ?? DateTimeOffset.UtcNow);
        _current[tagPublicId] = update;
        return ValueTask.FromResult(update);
    }

    public ValueTask<TagCurrentState?> GetCurrentAsync(string tagPublicId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_owned.TryGetValue(tagPublicId, out var owned) && _current.TryGetValue(tagPublicId, out var update)
            ? new TagCurrentState(owned.Tag, update)
            : null);

    public ValueTask<TagWriteResult> WriteAsync(TagWriteCommand command, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public sealed record Reading(ScadexValue Value, ScadexQuality Quality);

    public Reading? Latest(string tagPublicId) =>
        _current.TryGetValue(tagPublicId, out var update) ? new Reading(update.Value, update.Quality) : null;

    public int PublishedCount(string tagPublicId, ScadexQualityCode? quality = null) =>
        Published.Count(entry => entry.Tag == tagPublicId && (quality is null || entry.Quality.Code == quality));
}

/// <summary>A module state store in memory.</summary>
internal sealed class FakeModbusState : IModuleStateStore
{
    private readonly ConcurrentDictionary<string, string> _entries = new(StringComparer.Ordinal);

    public ValueTask<IReadOnlyList<ModuleStateEntry>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<ModuleStateEntry>>(_entries
            .Where(pair => prefix is null || pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(pair => new ModuleStateEntry(pair.Key, pair.Value, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch))
            .ToList());

    public ValueTask<ModuleStateEntry?> GetAsync(string key, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_entries.TryGetValue(key, out var json) ? new ModuleStateEntry(key, json, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch) : null);

    public ValueTask PutAsync(string key, string json, CancellationToken cancellationToken = default)
    {
        _entries[key] = json;
        return ValueTask.CompletedTask;
    }

    public ValueTask DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        _entries.TryRemove(key, out _);
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeModbusContext(string directory) : IModuleContext
{
    public FakeModbusTags FakeTags { get; } = new();
    public ITagRuntime Tags => FakeTags;
    public IModuleStateStore State { get; } = new FakeModbusState();
    public ILogger Logger { get; } = NullLogger.Instance;
    public string DataDirectory => directory;
}

internal static class ModbusTestHelpers
{
    public static ScadexValue Long(long value) => ScadexValue.From(value);

    public static async Task<bool> UntilAsync(Func<bool> condition, int milliseconds = 5000)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }
        return condition();
    }

    public static ModbusConnectionConfig Config(int port, int pollMs = 20, int timeoutMs = 1000, int maxRegisters = 100, int gap = 0, ModbusByteOrder order = ModbusByteOrder.ABCD) =>
        new("device", "Test device", "127.0.0.1", true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            port, 1, pollMs, timeoutMs, order, maxRegisters, gap);

    public static ModbusBinding Binding(ModbusArea area, int address, ModbusDataType type, int registers = 0, int? bit = null, ModbusByteOrder? order = null, byte? unit = null) =>
        new(area, address, type, unit, order, registers == 0 ? type.Registers(1) : registers, bit);
}
