using System.IO.Ports;
using System.Net.Sockets;

namespace Rig2Cast.Keyers;

public sealed class TcpCwKeyerTransport(string host, int port) : ICwKeyerTransport
{
    private TcpClient? _client;
    private NetworkStream Stream => _client?.GetStream() ??
        throw new InvalidOperationException("CW keyer TCP transport is not open.");

    public async ValueTask OpenAsync(CancellationToken cancellationToken)
    {
        if (_client is not null) throw new InvalidOperationException("CW keyer TCP transport is already open.");
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            _client = client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        await Stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
        Stream.ReadAsync(buffer, cancellationToken);

    public ValueTask DisposeAsync()
    {
        _client?.Dispose();
        _client = null;
        return ValueTask.CompletedTask;
    }
}

public sealed class SerialCwKeyerTransport(string portName, int baudRate = 1200) : ICwKeyerTransport
{
    private SerialPort? _port;
    private Stream Stream => _port?.BaseStream ??
        throw new InvalidOperationException("CW keyer serial transport is not open.");

    public ValueTask OpenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_port is not null) throw new InvalidOperationException("CW keyer serial transport is already open.");
        _port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            DtrEnable = false,
            RtsEnable = false
        };
        _port.Open();
        return ValueTask.CompletedTask;
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        await Stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        await Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
        Stream.ReadAsync(buffer, cancellationToken);

    public ValueTask DisposeAsync()
    {
        _port?.Dispose();
        _port = null;
        return ValueTask.CompletedTask;
    }
}
