using System.Buffers.Binary;
using System.Net.Sockets;

namespace Scadex.Modules.Modbus;

/// <summary>The device answered, and said no. It is there and talking, so the connection stays up.</summary>
internal sealed class ModbusException(byte function, byte code) : Exception(Describe(function, code))
{
    public byte Function { get; } = function;
    public byte Code { get; } = code;

    /// <summary>Whether asking for different addresses, or fewer, could make the same request work.</summary>
    public bool IsAboutTheRequest => Code is 0x01 or 0x02 or 0x03;

    public static string Meaning(byte code) => code switch
    {
        0x01 => "Illegal function",
        0x02 => "Illegal data address",
        0x03 => "Illegal data value",
        0x04 => "Server device failure",
        0x05 => "Acknowledge (still working on it)",
        0x06 => "Server device busy",
        0x08 => "Memory parity error",
        0x0A => "Gateway path unavailable",
        0x0B => "Gateway target device failed to respond",
        _ => "Unknown exception",
    };

    private static string Describe(byte function, byte code) => $"{Meaning(code)} ({code:X2})";
}

/// <summary>The link to the device is gone or can't be trusted any more: it didn't answer in time, hung up, or sent nonsense.</summary>
internal sealed class ModbusConnectionException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// A Modbus TCP client: one connection, one request in flight at a time (many devices serve no more than that). Each request
/// is a function code the device may refuse, which throws <see cref="ModbusException"/> and leaves the connection usable, or a
/// transport failure, which throws <see cref="ModbusConnectionException"/> and closes it: after a timeout there is no telling
/// whether an answer is still on its way, so the next request starts on a fresh connection.
/// </summary>
internal sealed class ModbusTcpClient(string host, int port, TimeSpan timeout) : IDisposable
{
    public const int MaxReadRegisters = 125;
    public const int MaxReadBits = 2000;
    public const int MaxWriteRegisters = 123;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private ushort _transaction;

    public bool Connected => _stream is not null && _tcp is { Connected: true };

    public async Task ConnectAsync(CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await tcp.ConnectAsync(host, port, limit.Token);
            // A device that lost power leaves no FIN: let the system find a dead link even while nothing is being asked.
            tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            tcp.Dispose();
            throw new ModbusConnectionException($"{host}:{port} did not answer within {timeout.TotalSeconds:0.#} s.");
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            tcp.Dispose();
            throw new ModbusConnectionException(ex is SocketException socket ? $"{host}:{port}: {socket.Message}" : ex.Message, ex);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
        _tcp = tcp;
        _stream = tcp.GetStream();
    }

    public async Task<bool[]> ReadBitsAsync(byte unit, ModbusArea area, int address, int count, CancellationToken ct)
    {
        if (!area.IsBits()) throw new ArgumentException($"{area.Label()} hold words, not bits.", nameof(area));
        CheckRange(address, count, MaxReadBits);
        var response = await ExchangeAsync(unit, Request(area == ModbusArea.Coil ? (byte)1 : (byte)2, address, count), ct);
        var bytes = (count + 7) / 8;
        if (response.Length != 2 + bytes || response[1] != bytes) throw Garbled(response[0]);
        var bits = new bool[count];
        for (var i = 0; i < count; i++) bits[i] = (response[2 + i / 8] & (1 << (i % 8))) != 0;
        return bits;
    }

    public async Task<ushort[]> ReadRegistersAsync(byte unit, ModbusArea area, int address, int count, CancellationToken ct)
    {
        if (area.IsBits()) throw new ArgumentException($"{area.Label()} hold bits, not words.", nameof(area));
        CheckRange(address, count, MaxReadRegisters);
        var response = await ExchangeAsync(unit, Request(area == ModbusArea.Holding ? (byte)3 : (byte)4, address, count), ct);
        if (response.Length != 2 + 2 * count || response[1] != 2 * count) throw Garbled(response[0]);
        var words = new ushort[count];
        for (var i = 0; i < count; i++) words[i] = BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(2 + 2 * i));
        return words;
    }

    public async Task WriteCoilAsync(byte unit, int address, bool value, CancellationToken ct)
    {
        CheckRange(address, 1, 1);
        var response = await ExchangeAsync(unit, Request(5, address, value ? 0xFF00 : 0x0000), ct);
        if (response.Length != 5) throw Garbled(5);
    }

    public async Task WriteRegisterAsync(byte unit, int address, ushort value, CancellationToken ct)
    {
        CheckRange(address, 1, 1);
        var response = await ExchangeAsync(unit, Request(6, address, value), ct);
        if (response.Length != 5) throw Garbled(6);
    }

    public async Task WriteRegistersAsync(byte unit, int address, IReadOnlyList<ushort> values, CancellationToken ct)
    {
        CheckRange(address, values.Count, MaxWriteRegisters);
        var pdu = new byte[6 + 2 * values.Count];
        pdu[0] = 16;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1), (ushort)address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3), (ushort)values.Count);
        pdu[5] = (byte)(2 * values.Count);
        for (var i = 0; i < values.Count; i++) BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(6 + 2 * i), values[i]);
        var response = await ExchangeAsync(unit, pdu, ct);
        if (response.Length != 5) throw Garbled(16);
    }

    private static byte[] Request(byte function, int address, int value)
    {
        var pdu = new byte[5];
        pdu[0] = function;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1), (ushort)address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3), (ushort)value);
        return pdu;
    }

    private static void CheckRange(int address, int count, int max)
    {
        if (address is < 0 or > 0xFFFF) throw new ArgumentOutOfRangeException(nameof(address), address, "A Modbus address is 0 to 65535.");
        if (count < 1 || count > max) throw new ArgumentOutOfRangeException(nameof(count), count, $"A request carries 1 to {max} items.");
        if (address + count > 0x10000) throw new ArgumentOutOfRangeException(nameof(count), count, "The request runs past the last address, 65535.");
    }

    private ModbusConnectionException Garbled(byte function)
    {
        Close();
        return new ModbusConnectionException($"The answer to function {function} had the wrong shape, so this isn't a Modbus device or the link is damaged.");
    }

    /// <summary>Sends one request and returns the PDU of its answer (function code first). Throws <see cref="ModbusException"/> for an exception answer.</summary>
    private async Task<byte[]> ExchangeAsync(byte unit, byte[] pdu, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var stream = _stream ?? throw new ModbusConnectionException("Not connected.");
            var transaction = ++_transaction;
            var frame = new byte[7 + pdu.Length];
            BinaryPrimitives.WriteUInt16BigEndian(frame, transaction);
            // Bytes 2 and 3 are the protocol id, 0 for Modbus.
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4), (ushort)(pdu.Length + 1));
            frame[6] = unit;
            pdu.CopyTo(frame, 7);

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try
            {
                await stream.WriteAsync(frame, limit.Token);
                var header = new byte[7];
                while (true)
                {
                    await ReadExactAsync(stream, header, limit.Token);
                    var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
                    if (BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2)) != 0 || length is < 2 or > 254)
                        throw new ModbusConnectionException("The device sent something that isn't Modbus TCP.");
                    var body = new byte[length - 1];
                    await ReadExactAsync(stream, body, limit.Token);
                    // An answer to an earlier request that had already given up: not ours, and the next frame may be.
                    if (BinaryPrimitives.ReadUInt16BigEndian(header) != transaction) continue;
                    if ((body[0] & 0x80) != 0)
                        throw new ModbusException((byte)(body[0] & 0x7F), body.Length > 1 ? body[1] : (byte)0);
                    if (body[0] != pdu[0]) throw new ModbusConnectionException($"The device answered function {body[0]} to a request for function {pdu[0]}.");
                    return body;
                }
            }
            catch (ModbusException)
            {
                throw;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Close();
                throw new ModbusConnectionException($"The device did not answer within {timeout.TotalSeconds:0.#} s.");
            }
            catch (ModbusConnectionException)
            {
                Close();
                throw;
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                Close();
                throw new ModbusConnectionException(ex.Message, ex);
            }
            catch
            {
                // Cancelled by the caller part way through a frame: the stream can't be read from again.
                Close();
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), ct);
            if (n == 0) throw new ModbusConnectionException("The device closed the connection.");
            read += n;
        }
    }

    private void Close()
    {
        var tcp = Interlocked.Exchange(ref _tcp, null);
        _stream = null;
        tcp?.Dispose();
    }

    // The gate is left undisposed: a request still waiting on it when the link shuts down finds the connection closed instead of a disposed lock.
    public void Dispose() => Close();
}
