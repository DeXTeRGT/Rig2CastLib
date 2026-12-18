using System.Net.Sockets;

namespace Rig2Cast.SoftwareWinKey;

internal sealed class WinKeySession : IDisposable
{
    private const byte ProtocolVersion = 23;
    private readonly NetworkStream _stream;
    private readonly MorseKeyer _keyer;
    private readonly object _writeSync = new();
    private ParserState _state;
    private int _remaining;
    private readonly List<byte> _parameters = [];
    private bool _hostOpen;
    private bool _serialEcho;
    private int _bufferedWpm;
    private int _lastStatus = -1;
    private int _disposed;
    private Exception? _keyerFailure;

    public WinKeySession(NetworkStream stream, IKeyOutput output, int initialWpm)
    {
        _stream = stream;
        _bufferedWpm = initialWpm;
        _keyer = new MorseKeyer(output, initialWpm, SendByte, OnKeyerStatus, OnKeyerFailure);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[256];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int count = await _stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (count == 0) return;
                for (int index = 0; index < count; index++) ProcessByte(buffer[index]);
            }
        }
        catch (Exception error) when (_keyerFailure is not null &&
            (error is IOException or ObjectDisposedException))
        {
            throw new IOException("CW key output failed; the WinKey session was stopped safely.", _keyerFailure);
        }
    }

    private void OnKeyerFailure(Exception error)
    {
        if (Interlocked.CompareExchange(ref _keyerFailure, error, null) is not null) return;
        try { _stream.Close(); }
        catch (Exception closeError) when (closeError is IOException or ObjectDisposedException) { }
    }

    private void ProcessByte(byte value)
    {
        if (_state == ParserState.Admin)
        {
            ProcessAdmin(value);
            return;
        }
        if (_state == ParserState.AdminEcho)
        {
            SendByte(value);
            _state = ParserState.Free;
            return;
        }
        if (_state != ParserState.Free)
        {
            _parameters.Add(value);
            if (--_remaining == 0) CompleteCommand();
            return;
        }
        if (value >= 0x20)
        {
            if (_hostOpen) _keyer.Enqueue((char)value, _bufferedWpm, _serialEcho ? [value] : []);
            return;
        }

        switch (value)
        {
            case 0x00: _state = ParserState.Admin; break;
            case 0x07: SendByte(0x80); break;
            case 0x08: break; // Backspace is accepted; queued removal is not exposed by the timing queue yet.
            case 0x0a: _keyer.Clear(); break;
            case 0x13: break;
            case 0x15: SendStatus(_keyer.IsBusy, _keyer.IsAlmostFull, true); break;
            case 0x1e: _bufferedWpm = _keyer.Settings.Wpm; break;
            case 0x1f: break;
            case 0x04: Begin(ParserState.PttTiming, 2); break;
            case 0x05: Begin(ParserState.Ignore, 3); break;
            case 0x0f: Begin(ParserState.LoadDefaults, 15); break;
            case 0x1b: Begin(ParserState.Prosign, 2); break;
            case 0x02: Begin(ParserState.Speed, 1); break;
            case 0x03: Begin(ParserState.Weighting, 1); break;
            case 0x0b: Begin(ParserState.Tune, 1); break;
            case 0x0d: Begin(ParserState.Farnsworth, 1); break;
            case 0x0e: Begin(ParserState.Mode, 1); break;
            case 0x10: Begin(ParserState.FirstExtension, 1); break;
            case 0x11: Begin(ParserState.Compensation, 1); break;
            case 0x17: Begin(ParserState.Ratio, 1); break;
            case 0x1c: Begin(ParserState.BufferedSpeed, 1); break;
            default: Begin(ParserState.Ignore, 1); break;
        }
    }

    private void ProcessAdmin(byte command)
    {
        _state = ParserState.Free;
        switch (command)
        {
            case 0x01:
                _hostOpen = false;
                _serialEcho = false;
                _lastStatus = -1;
                _keyer.Clear();
                break;
            case 0x02:
                _hostOpen = false;
                _keyer.Clear();
                _hostOpen = true;
                _lastStatus = -1;
                SendByte(ProtocolVersion);
                break;
            case 0x03:
                _hostOpen = false;
                _keyer.Clear();
                break;
            case 0x04: _state = ParserState.AdminEcho; break;
            case 0x05: SendByte(0); break;
            case 0x06: SendByte(ProtocolVersion); break;
            case 0x09: SendByte(2); break;
            case 0x10: SendByte(0); break;
            case 0x15: SendByte(50); break;
            case 0x17: SendByte(3); break;
            case 0x18: SendByte(2); break;
            case 0x00: Begin(ParserState.Ignore, 1); break;
            case 0x0f: Begin(ParserState.Ignore, 1); break;
            case 0x13: Begin(ParserState.Ignore, 2); break;
            case 0x16: Begin(ParserState.Ignore, 1); break;
            case 0x19: Begin(ParserState.Ignore, 1); break;
        }
    }

    private void Begin(ParserState state, int count)
    {
        _state = state;
        _remaining = count;
        _parameters.Clear();
    }

    private void CompleteCommand()
    {
        byte first = _parameters[0];
        switch (_state)
        {
            case ParserState.Speed:
                if (first is >= 5 and <= 99)
                {
                    _keyer.Update(settings => settings with { Wpm = first });
                    _bufferedWpm = first;
                }
                break;
            case ParserState.BufferedSpeed:
                if (first is >= 5 and <= 99) _bufferedWpm = first;
                break;
            case ParserState.Weighting:
                _keyer.Update(settings => settings with { Weighting = Math.Clamp((int)first, 10, 90) });
                break;
            case ParserState.Ratio:
                _keyer.Update(settings => settings with { Ratio = Math.Clamp((int)first, 33, 66) });
                break;
            case ParserState.Compensation:
                _keyer.Update(settings => settings with { CompensationMs = first });
                break;
            case ParserState.FirstExtension:
                _keyer.Update(settings => settings with { FirstExtensionMs = first });
                break;
            case ParserState.Mode:
                _serialEcho = (first & 0x04) != 0;
                break;
            case ParserState.Prosign:
                _keyer.EnqueueProsign((char)_parameters[0], (char)_parameters[1], _bufferedWpm);
                break;
            case ParserState.Tune:
                _keyer.Tune(first != 0);
                break;
            case ParserState.LoadDefaults:
                byte mode = _parameters[0];
                byte speed = _parameters[1];
                byte weighting = _parameters[2];
                _serialEcho = (mode & 0x04) != 0;
                if (speed is >= 5 and <= 99) _bufferedWpm = speed;
                _keyer.Update(settings => settings with
                {
                    Wpm = speed is >= 5 and <= 99 ? speed : settings.Wpm,
                    Weighting = Math.Clamp((int)weighting, 10, 90)
                });
                break;
        }
        _state = ParserState.Free;
        _parameters.Clear();
    }

    private void OnKeyerStatus(bool busy, bool almostFull) => SendStatus(busy, almostFull, false);

    private void SendStatus(bool busy, bool almostFull, bool force)
    {
        if (!_hostOpen) return;
        byte status = 0xc0;
        if (busy) status |= 0x04;
        if (almostFull) status |= 0x01;
        if (!force && _lastStatus == status) return;
        _lastStatus = status;
        SendByte(status);
    }

    private void SendByte(byte value)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            lock (_writeSync) _stream.WriteByte(value);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _keyer.Dispose();
    }

    private enum ParserState
    {
        Free, Admin, AdminEcho, Ignore, Speed, Weighting, PttTiming, Tune, Farnsworth, Mode,
        FirstExtension, Compensation, Ratio, BufferedSpeed, Prosign, LoadDefaults
    }
}
