using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Scadex.Sdk.Drivers;
using Scadex.Sdk.Modules;
using Scadex.Sdk.Tags;

namespace Scadex.Modules.Modbus;

/// <summary>
/// One device connection: keeps a TCP link open, polls the registers its tags are bound to in as few requests as it can, and
/// turns what comes back into tag values. A value is published when it changes, when its quality does, and every so often
/// even if neither did, so a tag that is read fine and never moves still shows a fresh time.
/// </summary>
internal sealed class ModbusLink : IAsyncDisposable
{
    private const int MaxPublishBatch = 256;
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    // Marked: a quality the link set itself (bad on a lost link), not a value the device sent.
    private sealed record Sample(string PublicId, ScadexValue Value, ScadexQuality Quality, DateTimeOffset At, bool Marked = false);
    private sealed record Last(ScadexValue Value, ScadexQualityCode Code, string? Detail, DateTimeOffset At);
    private sealed record Plan(IReadOnlyList<ReadGroup> Groups, IReadOnlyList<PlannedTag> Tags);

    private readonly ModbusConnectionConfig _config;
    private readonly ITagRuntime _tags;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _refreshes = new(1, 1);
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly ConcurrentDictionary<string, Last> _last = new(StringComparer.Ordinal);
    // Tags whose read the device refused: each is read by itself until the link next reconnects.
    private readonly ConcurrentDictionary<string, bool> _alone = new(StringComparer.Ordinal);
    private readonly Channel<Sample> _samples = Channel.CreateBounded<Sample>(new BoundedChannelOptions(16_384)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
    });
    private volatile Plan _plan = new([], []);
    private volatile bool _refreshNeeded = true;
    private volatile ModbusTcpClient? _client;
    private Task? _connection;
    private Task? _publisher;
    private readonly object _stateGate = new();
    private LinkState _state = LinkState.Connecting;

    public ModbusLink(ModbusConnectionConfig config, ITagRuntime tags, ILogger log)
    {
        _config = config;
        _tags = tags;
        _log = log;
    }

    public ModbusConnectionConfig Config => _config;
    public bool Connected => _client is { Connected: true };
    public LinkState State { get { lock (_stateGate) return _state; } }
    public DateTimeOffset StateChangedAt { get; private set; } = DateTimeOffset.UtcNow;
    public string? LastError { get; private set; }
    public int TagCount => _plan.Tags.Count;
    public int RequestCount => _plan.Groups.Count;
    public ConnectionMeter Meter { get; } = new();
    public IReadOnlyCollection<string> BoundTagIds => _plan.Tags.Select(tag => tag.TagId).ToHashSet(StringComparer.Ordinal);

    public void Start()
    {
        _connection = Task.Run(() => KeepConnectedAsync(_stop.Token));
        _publisher = Task.Run(() => PublishSamplesAsync(_stop.Token));
    }

    /// <summary>
    /// Opens a throwaway connection and asks the device for one register, without touching the running link. A device that
    /// answers with an exception is as good as one that answers with data: something there speaks Modbus.
    /// </summary>
    public static async Task<(bool Success, string Message, double LatencyMs)> TestAsync(ModbusConnectionConfig config, CancellationToken ct)
    {
        using var client = new ModbusTcpClient(config.Host, config.Port, TimeSpan.FromMilliseconds(config.TimeoutMs));
        var watch = Stopwatch.StartNew();
        try
        {
            await client.ConnectAsync(ct);
            try
            {
                await client.ReadRegistersAsync(config.UnitId, ModbusArea.Holding, 0, 1, ct);
                return (true, $"The device answered unit {config.UnitId}.", watch.Elapsed.TotalMilliseconds);
            }
            catch (ModbusException ex)
            {
                return (true, $"The device answered unit {config.UnitId} with \"{ex.Message}\", so a Modbus server is there.", watch.Elapsed.TotalMilliseconds);
            }
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
        {
            return (false, ex.Message, watch.Elapsed.TotalMilliseconds);
        }
    }

    /// <summary>
    /// Re-reads this connection's tags and plans the requests that read them. Never throws: a failure is retried by the
    /// connection loop, because the change that triggered it has already been committed. Tags in <paramref name="restart"/>
    /// are published again at the next read even when their value hasn't changed.
    /// </summary>
    public async Task RefreshBindingsAsync(CancellationToken ct, IReadOnlyCollection<string>? restart = null)
    {
        _refreshNeeded = true;
        try
        {
            await _refreshes.WaitAsync(ct);
            try
            {
                var planned = new List<PlannedTag>();
                var known = new HashSet<string>(StringComparer.Ordinal);
                var now = DateTimeOffset.UtcNow;
                foreach (var owned in await _tags.ListOwnedAsync(_config.Id, ct))
                {
                    if (!owned.Tag.Enabled) continue;
                    known.Add(owned.Tag.PublicId);
                    var (binding, error) = ModbusBinding.Parse(owned.Binding);
                    if (binding is null)
                    {
                        // A tag whose address can't be read says so, in its quality, rather than staying silent.
                        if (restart?.Contains(owned.Tag.PublicId) == true) _last.TryRemove(owned.Tag.PublicId, out _);
                        Emit(owned.Tag.PublicId, Held(owned.Tag.PublicId), new ScadexQuality(ScadexQualityCode.Bad, error), now, marked: true);
                    }
                    else
                    {
                        planned.Add(new PlannedTag(owned.Tag.PublicId, binding));
                    }
                }

                foreach (var id in restart ?? []) _last.TryRemove(id, out _);
                foreach (var id in _last.Keys.Where(id => !known.Contains(id))) _last.TryRemove(id, out _);
                foreach (var id in _alone.Keys.Where(id => !known.Contains(id))) _alone.TryRemove(id, out _);

                _plan = new Plan(
                    ModbusPlanner.Plan(planned, _config.UnitId, _config.MaxRegistersPerRead, _config.ReadGap, _alone.Keys.ToHashSet(StringComparer.Ordinal)),
                    planned);
                _refreshNeeded = false;
                Wake();
            }
            finally
            {
                _refreshes.Release();
            }
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException) _log.LogWarning(ex, "Could not update the tags of Modbus connection {Name}", _config.Name);
        }
    }

    /// <summary>Reads addresses straight from the device, for browsing. Not a poll: nothing is published.</summary>
    public async Task<ushort[]> ReadWordsAsync(byte unit, ModbusArea area, int address, int count, CancellationToken ct) =>
        await RequireClient().ReadRegistersAsync(unit, area, address, count, ct);

    public async Task<bool[]> ReadBitsAsync(byte unit, ModbusArea area, int address, int count, CancellationToken ct) =>
        await RequireClient().ReadBitsAsync(unit, area, address, count, ct);

    public async Task<TagWriteResult> WriteAsync(ModbusBinding binding, ScadexValue value, CancellationToken ct)
    {
        if (!binding.Area.IsWritable())
            return new(false, Error: $"{binding.Area.Label()} are read-only on a Modbus device.");
        ushort[] words = [];
        var on = false;
        try
        {
            // A coil, or one bit of a register, takes on or off; anything else takes the words its type makes.
            if (binding.Area == ModbusArea.Coil || binding.Bit is not null) on = ModbusCodec.ToBool(value);
            else words = ModbusCodec.Encode(binding, binding.ByteOrder ?? _config.ByteOrder, value);
        }
        catch (ArgumentException ex)
        {
            return new(false, Error: ex.Message);
        }

        var client = _client;
        if (client is not { Connected: true }) return new(false, Error: "The Modbus device is not connected.");
        var unit = binding.UnitId ?? _config.UnitId;

        // One write at a time: setting one bit of a register reads it first, and two of those would overwrite each other.
        await _writes.WaitAsync(ct);
        try
        {
            if (binding.Area == ModbusArea.Coil)
            {
                await client.WriteCoilAsync(unit, binding.Address, on, ct);
            }
            else if (binding.Bit is { } bit)
            {
                var current = (await client.ReadRegistersAsync(unit, ModbusArea.Holding, binding.Address, 1, ct))[0];
                var order = binding.ByteOrder ?? _config.ByteOrder;
                var word = ModbusCodec.ToBytes([current], order);
                var logical = (ushort)((word[0] << 8) | word[1]);
                logical = on ? (ushort)(logical | (1 << bit)) : (ushort)(logical & ~(1 << bit));
                await client.WriteRegisterAsync(unit, binding.Address, ModbusCodec.FromBytes([(byte)(logical >> 8), (byte)(logical & 0xFF)], order)[0], ct);
            }
            else if (words.Length == 1)
            {
                await client.WriteRegisterAsync(unit, binding.Address, words[0], ct);
            }
            else
            {
                await client.WriteRegistersAsync(unit, binding.Address, words, ct);
            }
        }
        catch (ModbusException ex)
        {
            return new(false, Error: $"The device refused the write: {ex.Message}.");
        }
        catch (ModbusConnectionException ex)
        {
            return new(false, Error: ex.Message);
        }
        finally
        {
            _writes.Release();
        }
        // Read what was written back at once, rather than at the next tick of the poll.
        Wake();
        return new(true);
    }

    private ModbusTcpClient RequireClient() =>
        _client is { Connected: true } client ? client : throw new ModbusConnectionException("The Modbus device is not connected.");

    internal void Transition(LinkState to, string reason)
    {
        LinkState from;
        lock (_stateGate)
        {
            from = _state;
            if (from == to || !LinkStates.CanMove(from, to)) return;
            _state = to;
            StateChangedAt = DateTimeOffset.UtcNow;
        }
        _log.Log(LinkStates.LevelOf(from, to), "Modbus connection {Name}: {From} -> {To} ({Reason})", _config.Name, from.Wire(), to.Wire(), reason);
    }

    private async Task KeepConnectedAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_refreshNeeded) await RefreshBindingsAsync(ct);
                if (_client is not { Connected: true })
                {
                    if (State == LinkState.Connected) Transition(LinkState.Disconnected, "the connection was lost");
                    await MarkBadAsync(LastError ?? "Not connected to the device.", ct);
                    Transition(LinkState.Connecting, "trying to connect");
                    await ConnectAsync(ct);
                }

                var started = Stopwatch.StartNew();
                await PollOnceAsync(ct);
                await WaitAsync(TimeSpan.FromMilliseconds(_config.PollIntervalMs) - started.Elapsed, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _log.LogDebug(ex, "Modbus connection {Name} failed", _config.Name);
                Transition(LinkState.Disconnected, State == LinkState.Connected ? ex.Message : "it could not connect");
                DropClient();
                try
                {
                    await MarkBadAsync(ex.Message, ct);
                    await Task.Delay(ReconnectDelay, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        var client = new ModbusTcpClient(_config.Host, _config.Port, TimeSpan.FromMilliseconds(_config.TimeoutMs));
        try
        {
            await client.ConnectAsync(ct);
        }
        catch
        {
            client.Dispose();
            throw;
        }
        _client = client;
        LastError = null;
        // A fresh start: every tag publishes what it reads, and a refused tag gets to try being read with its neighbours again.
        _last.Clear();
        _alone.Clear();
        _refreshNeeded = true;
        Transition(LinkState.Connected, "the connection is open");
        _log.LogInformation("Connected to Modbus device {Name} at {Host}:{Port}", _config.Name, _config.Host, _config.Port);
        await RefreshBindingsAsync(ct);
    }

    private void DropClient() => Interlocked.Exchange(ref _client, null)?.Dispose();

    /// <summary>One pass over the plan. A refused request marks its tags bad; a lost link ends the pass with an exception for the loop.</summary>
    private async Task PollOnceAsync(CancellationToken ct)
    {
        var client = RequireClient();
        var replan = false;
        foreach (var group in _plan.Groups)
        {
            if (group.RetryAt > DateTimeOffset.UtcNow) continue;
            try
            {
                if (group.Area.IsBits())
                {
                    var bits = await client.ReadBitsAsync(group.Unit, group.Area, group.Start, group.Count, ct);
                    Meter.Message();
                    var at = DateTimeOffset.UtcNow;
                    foreach (var tag in group.Tags)
                        Emit(tag.TagId, ScadexValue.From(bits[tag.Binding.Address - group.Start]), ScadexQuality.Good, at);
                }
                else
                {
                    var words = await client.ReadRegistersAsync(group.Unit, group.Area, group.Start, group.Count, ct);
                    Meter.Message();
                    var at = DateTimeOffset.UtcNow;
                    foreach (var tag in group.Tags)
                    {
                        var (value, quality) = ModbusCodec.Decode(tag.Binding, tag.Binding.ByteOrder ?? _config.ByteOrder,
                            words.AsSpan(tag.Binding.Address - group.Start, tag.Binding.Registers));
                        Emit(tag.TagId, value, quality, at);
                    }
                }
                group.RetryAt = default;
            }
            catch (ModbusException ex)
            {
                Meter.Message();
                var detail = $"The device refused the read of {group.Area.Label().ToLowerInvariant()} {group.Start}{(group.Count > 1 ? $" to {group.End}" : "")}: {ex.Message}";
                var quality = new ScadexQuality(ScadexQualityCode.Bad, detail);
                var at = DateTimeOffset.UtcNow;
                foreach (var tag in group.Tags) Emit(tag.TagId, Held(tag.TagId), quality, at, marked: true);

                if (group.Tags.Count > 1 && ex.IsAboutTheRequest)
                {
                    // One of these is wrong, and the others are not: read each by itself to find out which.
                    foreach (var tag in group.Tags) _alone[tag.TagId] = true;
                    replan = true;
                }
                else
                {
                    // Asking again every poll would only fill the device's log with the same refusal.
                    var wait = TimeSpan.FromMilliseconds(Math.Min(MaxRetryDelay.TotalMilliseconds, Math.Max(5000, _config.PollIntervalMs * 5)));
                    group.RetryAt = DateTimeOffset.UtcNow + wait;
                    _log.LogDebug("Modbus connection {Name}: {Detail}", _config.Name, detail);
                }
            }
        }
        if (replan) await RefreshBindingsAsync(ct);
    }

    /// <summary>Publishes a value if it differs from the last one published, or the last is a heartbeat old.</summary>
    private void Emit(string tagId, ScadexValue value, ScadexQuality quality, DateTimeOffset at, bool marked = false)
    {
        if (_last.TryGetValue(tagId, out var last)
            && last.Code == quality.Code && last.Detail == quality.Detail && last.Value == value && at - last.At < Heartbeat)
            return;
        _last[tagId] = new Last(value, quality.Code, quality.Detail, at);
        _samples.Writer.TryWrite(new Sample(tagId, value, quality, at, marked));
    }

    /// <summary>What a tag last read, for a bad quality that must not blank it.</summary>
    private ScadexValue Held(string tagId) => _last.TryGetValue(tagId, out var last) ? last.Value : ScadexValue.Null();

    private async Task WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        if (delay <= TimeSpan.Zero) return;
        try { await _wake.WaitAsync(delay, ct); }
        catch (ObjectDisposedException) { }
    }

    private void Wake()
    {
        try { if (_wake.CurrentCount == 0) _wake.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Forwards in groups, because each publish waits for the runtime's durable batch.</summary>
    private async Task PublishSamplesAsync(CancellationToken ct)
    {
        try
        {
            var batch = new List<Sample>(MaxPublishBatch);
            while (await _samples.Reader.WaitToReadAsync(ct))
            {
                batch.Clear();
                while (batch.Count < MaxPublishBatch && _samples.Reader.TryRead(out var sample)) batch.Add(sample);
                await Task.WhenAll(batch.Select(sample => PublishSampleAsync(sample, ct)));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task PublishSampleAsync(Sample sample, CancellationToken ct)
    {
        try
        {
            await _tags.PublishAsync(sample.PublicId, sample.Value, sample.Quality, sample.At, cancellationToken: ct);
            if (sample.Marked) Meter.Quality(sample.PublicId, sample.Quality.Code);
            else Meter.Value(sample.PublicId, sample.Quality.Code);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Could not store a value for tag {Tag}", sample.PublicId);
            Unsent(sample);
        }
    }

    /// <summary>
    /// The gateway refused a value, so the tag doesn't hold it: the next poll sends it again instead of waiting for a change or the heartbeat.
    /// Only while it is still the last one emitted: a newer one queued behind it is sent anyway.
    /// </summary>
    private void Unsent(Sample sample)
    {
        var sent = new Last(sample.Value, sample.Quality.Code, sample.Quality.Detail, sample.At);
        _last.TryUpdate(sample.PublicId, sent with { At = DateTimeOffset.MinValue }, sent);
    }

    /// <summary>
    /// A lost link keeps each tag's last value, but it can no longer be trusted. Queued with the live samples, so a backlog can't
    /// land after it and read as Good again.
    /// </summary>
    private async Task MarkBadAsync(string detail, CancellationToken ct)
    {
        var quality = new ScadexQuality(ScadexQualityCode.Bad, detail);
        foreach (var group in _plan.Tags.Chunk(64))
        {
            await Task.WhenAll(group.Select(async tag =>
            {
                try
                {
                    var value = _last.TryGetValue(tag.TagId, out var last)
                        ? last.Value
                        : (await _tags.GetCurrentAsync(tag.TagId, ct))?.Update.Value ?? ScadexValue.Null();
                    Emit(tag.TagId, value, quality, DateTimeOffset.UtcNow, marked: true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogDebug(ex, "Could not mark tag {Tag} bad", tag.TagId);
                }
            }));
        }
    }

    public async ValueTask DisposeAsync()
    {
        Transition(LinkState.Stopped, "the link was shut down");
        await _stop.CancelAsync();
        // Closing the socket first ends a read that is waiting on a device that has stopped answering.
        DropClient();
        foreach (var task in new[] { _connection, _publisher })
        {
            if (task is null) continue;
            try { await task; } catch (OperationCanceledException) { }
        }
        DropClient();
        _stop.Dispose();
        _refreshes.Dispose();
    }
}
