using System.Diagnostics;
using System.IO.Ports;

namespace Rig2Cast.SoftwareWinKey;

internal interface IKeyOutput : IDisposable
{
    void SetKeyDown(bool keyDown);
}

internal sealed class SerialKeyOutput : IKeyOutput
{
    private readonly SerialPort _port;
    private readonly ControlLine _line;
    private readonly bool _keyDownAsserted;
    private bool? _state;

    public SerialKeyOutput(string portName, ControlLine line, bool keyDownAsserted)
    {
        _line = line;
        _keyDownAsserted = keyDownAsserted;
        _port = new SerialPort(portName);
        _port.Open();
        SetKeyDown(false);
    }

    public void SetKeyDown(bool keyDown)
    {
        if (_state == keyDown) return;
        bool lineState = keyDown == _keyDownAsserted;
        if (_line == ControlLine.Dtr) _port.DtrEnable = lineState;
        else _port.RtsEnable = lineState;
        _state = keyDown;
    }

    public void Dispose()
    {
        try { SetKeyDown(false); }
        finally { _port.Dispose(); }
    }
}

internal sealed class DiagnosticKeyOutput(Action<string> write) : IKeyOutput
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private bool? _state;

    public void SetKeyDown(bool keyDown)
    {
        if (_state == keyDown) return;
        _state = keyDown;
        write($"KEY {(keyDown ? "DOWN" : "UP  ")}  {_clock.Elapsed.TotalMilliseconds,10:F3} ms");
    }

    public void Dispose() => SetKeyDown(false);
}
