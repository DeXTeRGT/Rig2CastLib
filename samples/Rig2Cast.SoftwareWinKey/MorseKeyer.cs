using System.Collections.Concurrent;
using System.Diagnostics;

namespace Rig2Cast.SoftwareWinKey;

internal sealed record KeyerSettings(int Wpm, int Weighting, int Ratio, int CompensationMs, int FirstExtensionMs);
internal sealed record QueuedCharacter(char Character, int Wpm, byte[] EchoBytes, long Generation);

internal sealed class MorseKeyer : IDisposable
{
    private readonly IKeyOutput _output;
    private readonly Action<byte> _echo;
    private readonly Action<bool, bool> _status;
    private readonly Action<Exception> _fault;
    private readonly ConcurrentQueue<QueuedCharacter> _queue = new();
    private readonly AutoResetEvent _available = new(false);
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _worker;
    private KeyerSettings _settings;
    private long _generation;
    private int _queued;
    private int _disposed;

    public MorseKeyer(IKeyOutput output, int initialWpm, Action<byte> echo, Action<bool, bool> status,
        Action<Exception> fault)
    {
        _output = output;
        _echo = echo;
        _status = status;
        _fault = fault;
        _settings = new(initialWpm, 50, 50, 0, 0);
        _worker = new Thread(Run) { IsBackground = true, Name = "Software WinKey timing", Priority = ThreadPriority.AboveNormal };
        _worker.Start();
    }

    public KeyerSettings Settings => Volatile.Read(ref _settings);
    public bool IsBusy => Volatile.Read(ref _queued) > 0;
    public bool IsAlmostFull => Volatile.Read(ref _queued) >= 85;

    public void Update(Func<KeyerSettings, KeyerSettings> change) =>
        Interlocked.Exchange(ref _settings, change(Settings));

    public void Enqueue(char character, int? speed = null, byte[]? echo = null)
    {
        if (character != ' ' && !MorseAlphabet.TryGet(character, out _)) return;
        int count = Interlocked.Increment(ref _queued);
        _queue.Enqueue(new(character, speed ?? Settings.Wpm, echo ?? [(byte)character], Volatile.Read(ref _generation)));
        _status(true, count >= 85);
        _available.Set();
    }

    public void EnqueueProsign(char first, char second, int? speed = null)
    {
        if (!MorseAlphabet.TryGet(first, out string firstCode) || !MorseAlphabet.TryGet(second, out string secondCode)) return;
        char synthetic = '\0';
        int count = Interlocked.Increment(ref _queued);
        _queue.Enqueue(new(synthetic, speed ?? Settings.Wpm, [(byte)first, (byte)second], Volatile.Read(ref _generation)));
        _prosignCodes.Enqueue(firstCode + secondCode);
        _status(true, count >= 85);
        _available.Set();
    }

    private readonly ConcurrentQueue<string> _prosignCodes = new();

    public void Clear()
    {
        Interlocked.Increment(ref _generation);
        while (_queue.TryDequeue(out _)) Interlocked.Decrement(ref _queued);
        while (_prosignCodes.TryDequeue(out _)) { }
        _output.SetKeyDown(false);
        _status(false, false);
        _available.Set();
    }

    public void Tune(bool enabled)
    {
        Clear();
        _output.SetKeyDown(enabled);
    }

    private void Run()
    {
        WaitHandle[] handles = [_available, _stop.Token.WaitHandle];
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                if (!_queue.TryDequeue(out QueuedCharacter? item))
                {
                    WaitHandle.WaitAny(handles);
                    continue;
                }
                if (item.Generation != Volatile.Read(ref _generation))
                {
                    CompleteItem();
                    continue;
                }
                try
                {
                    string? code = item.Character == '\0'
                        ? (_prosignCodes.TryDequeue(out string? prosignCode) ? prosignCode : null)
                        : (MorseAlphabet.TryGet(item.Character, out string characterCode) ? characterCode : null);
                    if (item.Character == ' ') PreciseDelay(4 * 1200.0 / item.Wpm, item.Generation);
                    else if (code is not null) SendCode(code, item.Wpm, item.Generation);
                    if (item.Generation == Volatile.Read(ref _generation))
                        foreach (byte echoByte in item.EchoBytes) _echo(echoByte);
                }
                catch (OperationCanceledException) { }
                catch (Exception error)
                {
                    DrainPending();
                    try { _fault(error); }
                    catch { /* A fault observer must never terminate the timing thread. */ }
                    return;
                }
                finally { CompleteItem(); }
            }
        }
        finally { TrySetKeyUp(); }
    }

    private void DrainPending()
    {
        Interlocked.Increment(ref _generation);
        while (_queue.TryDequeue(out _)) Interlocked.Decrement(ref _queued);
        while (_prosignCodes.TryDequeue(out _)) { }
    }

    private void TrySetKeyUp()
    {
        try { _output.SetKeyDown(false); }
        catch { /* The output is already faulted; disposal is still required. */ }
    }

    private void CompleteItem()
    {
        int remaining = Interlocked.Decrement(ref _queued);
        _status(remaining > 0, remaining >= 85);
    }

    private void SendCode(string code, int wpm, long generation)
    {
        KeyerSettings settings = Settings;
        double dit = 1200.0 / wpm;
        double weightFactor = settings.Weighting / 50.0;
        double dahUnits = 3.0 * settings.Ratio / 50.0;
        for (int index = 0; index < code.Length; index++)
        {
            double nominal = code[index] == '.' ? dit : dit * dahUnits;
            double extension = settings.CompensationMs + (index == 0 ? settings.FirstExtensionMs : 0);
            _output.SetKeyDown(true);
            PreciseDelay(Math.Max(1, nominal * weightFactor + extension), generation);
            _output.SetKeyDown(false);
            if (index + 1 < code.Length)
                PreciseDelay(Math.Max(1, 2 * dit - dit * weightFactor - settings.CompensationMs), generation);
        }
        PreciseDelay(3 * dit, generation);
    }

    private void PreciseDelay(double milliseconds, long generation)
    {
        long start = Stopwatch.GetTimestamp();
        long target = start + (long)(milliseconds * Stopwatch.Frequency / 1000.0);
        while (true)
        {
            if (_stop.IsCancellationRequested || generation != Volatile.Read(ref _generation))
                throw new OperationCanceledException();
            long remaining = target - Stopwatch.GetTimestamp();
            if (remaining <= 0) return;
            double remainingMs = remaining * 1000.0 / Stopwatch.Frequency;
            if (remainingMs > 3) Thread.Sleep(Math.Max(1, (int)remainingMs - 2));
            else Thread.SpinWait(80);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _available.Set();
        _worker.Join();
        TrySetKeyUp();
        _available.Dispose();
        _stop.Dispose();
        _output.Dispose();
    }
}
