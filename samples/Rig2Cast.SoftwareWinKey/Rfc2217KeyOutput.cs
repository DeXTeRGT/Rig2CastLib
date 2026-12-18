using System.Net.Sockets;

namespace Rig2Cast.SoftwareWinKey;

internal sealed class Rfc2217KeyOutput : IKeyOutput
{
    private const byte Iac = 255;
    private const byte Will = 251;
    private const byte Do = 253;
    private const byte Subnegotiation = 250;
    private const byte EndSubnegotiation = 240;
    private const byte ComPortOption = 44;
    private const byte SetControl = 5;
    private const byte ServerSetControl = 105;
    private readonly TcpClient _client = new();
    private readonly NetworkStream _stream;
    private readonly ControlLine _line;
    private readonly bool _keyDownAsserted;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _serverAcceptsCommands = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _reader;
    private Exception? _failure;
    private bool? _state;
    private int _disposed;

    public Task Completion => _reader;
    public Exception? Failure => Volatile.Read(ref _failure);

    public Rfc2217KeyOutput(string host, int port, ControlLine line, bool keyDownAsserted)
    {
        _line = line;
        _keyDownAsserted = keyDownAsserted;
        try
        {
            _client.NoDelay = true;
            _client.ConnectAsync(host, port).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            _stream = _client.GetStream();
            _reader = ReadLoopAsync(_stop.Token);
            Write([Iac, Will, ComPortOption, Iac, Do, ComPortOption]);
            _serverAcceptsCommands.Task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            // Establish a known safe baseline before applying configured polarity.
            SendControl(9);  // DTR off
            SendControl(12); // RTS off
            SetKeyDown(false);
        }
        catch
        {
            _stop.Cancel();
            _client.Dispose();
            _stop.Dispose();
            throw;
        }
    }

    public void SetKeyDown(bool keyDown)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_failure is not null) throw new IOException("The RFC 2217 connection failed.", _failure);
        if (_state == keyDown) return;
        bool lineState = keyDown == _keyDownAsserted;
        byte control = _line switch
        {
            ControlLine.Dtr => lineState ? (byte)8 : (byte)9,
            ControlLine.Rts => lineState ? (byte)11 : (byte)12,
            _ => throw new InvalidOperationException($"Unsupported control line {_line}.")
        };
        SendControl(control);
        _state = keyDown;
    }

    private void SendControl(byte control) =>
        Write([Iac, Subnegotiation, ComPortOption, SetControl, control, Iac, EndSubnegotiation]);

    private void Write(ReadOnlySpan<byte> bytes)
    {
        try { _stream.Write(bytes); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or SocketException)
        {
            _failure = error;
            throw new IOException("Unable to write to the RFC 2217 server.", error);
        }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        var subnegotiation = new List<byte>();
        TelnetState state = TelnetState.Data;
        byte negotiationCommand = 0;
        byte[] one = new byte[1];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int count = await _stream.ReadAsync(one, cancellationToken).ConfigureAwait(false);
                if (count == 0) throw new EndOfStreamException("The RFC 2217 server closed the connection.");
                byte value = one[0];
                switch (state)
                {
                    case TelnetState.Data:
                        if (value == Iac) state = TelnetState.Iac;
                        break;
                    case TelnetState.Iac:
                        if (value is Will or Do or 252 or 254)
                        {
                            negotiationCommand = value;
                            state = TelnetState.NegotiationOption;
                        }
                        else if (value == Subnegotiation)
                        {
                            subnegotiation.Clear();
                            state = TelnetState.Subnegotiation;
                        }
                        else state = TelnetState.Data;
                        break;
                    case TelnetState.NegotiationOption:
                        ProcessNegotiation(negotiationCommand, value);
                        state = TelnetState.Data;
                        break;
                    case TelnetState.Subnegotiation:
                        if (value == Iac) state = TelnetState.SubnegotiationIac;
                        else subnegotiation.Add(value);
                        break;
                    case TelnetState.SubnegotiationIac:
                        if (value == EndSubnegotiation)
                        {
                            ProcessSubnegotiation(subnegotiation);
                            state = TelnetState.Data;
                        }
                        else
                        {
                            if (value == Iac) subnegotiation.Add(Iac);
                            state = TelnetState.Subnegotiation;
                        }
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            _failure = error;
            _serverAcceptsCommands.TrySetException(error);
        }
    }

    private void ProcessNegotiation(byte command, byte option)
    {
        if (option != ComPortOption) return;
        if (command == Do) _serverAcceptsCommands.TrySetResult();
        else if (command == 254)
        {
            var error = new IOException("The server refused RFC 2217 COM-PORT-OPTION negotiation.");
            _serverAcceptsCommands.TrySetException(error);
        }
    }

    private static void ProcessSubnegotiation(List<byte> bytes)
    {
        // SET-CONTROL acknowledgements are deliberately consumed asynchronously:
        // waiting for a network round trip on every element would distort CW timing.
        _ = bytes.Count >= 3 && bytes[0] == ComPortOption && bytes[1] == ServerSetControl;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            if (_state is not false)
            {
                bool inactiveLineState = false == _keyDownAsserted;
                byte control = _line == ControlLine.Dtr
                    ? (inactiveLineState ? (byte)8 : (byte)9)
                    : (inactiveLineState ? (byte)11 : (byte)12);
                SendControl(control);
            }
        }
        catch (IOException) { }
        finally
        {
            _stop.Cancel();
            _client.Dispose();
            try { _reader.GetAwaiter().GetResult(); }
            catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException) { }
            _stop.Dispose();
        }
    }

    private enum TelnetState { Data, Iac, NegotiationOption, Subnegotiation, SubnegotiationIac }
}
