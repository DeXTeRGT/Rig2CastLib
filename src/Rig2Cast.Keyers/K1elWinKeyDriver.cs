using System.Globalization;
using System.Text;

namespace Rig2Cast.Keyers;

public sealed class K1elWinKeyDriverFactory : ICwKeyerDriverFactory
{
    public CwKeyerModelDescriptor Model { get; } = new(
        "k1el.winkey", "K1EL", "WinKey compatible", ["Tcp", "Serial"], 1200);

    public async ValueTask<ICwKeyer> OpenAsync(ICwKeyerTransport transport,
        IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
    {
        int resetDelayMilliseconds = 500;
        if (settings.TryGetValue("resetDelayMilliseconds", out string? configuredDelay) &&
            (!int.TryParse(configuredDelay, NumberStyles.Integer, CultureInfo.InvariantCulture, out resetDelayMilliseconds) ||
             resetDelayMilliseconds is < 0 or > 5000))
            throw new ArgumentException("WinKey resetDelayMilliseconds must be between 0 and 5000.", nameof(settings));
        bool hostBufferingEnabled = settings.TryGetValue("hostBufferingEnabled", out string? configuredBuffering) &&
            bool.TryParse(configuredBuffering, out bool enabled) && enabled;
        bool contestSpacingEnabled = settings.TryGetValue("contestSpacingEnabled", out string? configuredContestSpacing) &&
            bool.TryParse(configuredContestSpacing, out bool contestEnabled) && contestEnabled;
        byte baseModeRegister = 0x10; // Iambic A, matching the existing K3NG profile default.
        bool modeRegisterConfigured = settings.TryGetValue("modeRegister", out string? configuredModeRegister);
        if (modeRegisterConfigured &&
            (!byte.TryParse(configuredModeRegister, NumberStyles.Integer, CultureInfo.InvariantCulture, out baseModeRegister)))
            throw new ArgumentException("WinKey modeRegister must be a decimal byte between 0 and 255.", nameof(settings));
        int extraBuffering = 0;
        if (settings.TryGetValue("extraBuffering", out string? configuredExtra) &&
            (!int.TryParse(configuredExtra, NumberStyles.Integer, CultureInfo.InvariantCulture, out extraBuffering) ||
             extraBuffering is < 0 or > 9))
            throw new ArgumentException("WinKey extraBuffering must be between 0 and 9.", nameof(settings));
        int defaultWpm = ParseSetting(settings, "defaultWpm", 25, 5, 99);
        int weighting = ParseSetting(settings, "weighting", 50, 10, 90);
        int dahToDitRatio = ParseSetting(settings, "dahToDitRatio", 50, 33, 66);
        int keyingCompensationMilliseconds = ParseSetting(settings, "keyingCompensationMilliseconds", 0, 0, 255);
        int firstExtensionMilliseconds = ParseSetting(settings, "firstExtensionMilliseconds", 0, 0, 255);
        await transport.OpenAsync(cancellationToken).ConfigureAwait(false);
        var driver = new K1elWinKeyDriver(transport, resetDelayMilliseconds, hostBufferingEnabled, extraBuffering,
            contestSpacingEnabled, baseModeRegister, defaultWpm, weighting, dahToDitRatio,
            keyingCompensationMilliseconds, firstExtensionMilliseconds);
        try
        {
            await driver.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return driver;
        }
        catch
        {
            await driver.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static int ParseSetting(IReadOnlyDictionary<string, string> settings, string name, int defaultValue,
        int minimum, int maximum)
    {
        if (!settings.TryGetValue(name, out string? configured)) return defaultValue;
        if (!int.TryParse(configured, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ||
            value < minimum || value > maximum)
            throw new ArgumentException($"WinKey {name} must be between {minimum} and {maximum}.", nameof(settings));
        return value;
    }
}

public sealed class K1elWinKeyDriver : ICwKeyer
{
    private const byte Admin = 0x00;
    private const byte AdminReset = 0x01;
    private const byte AdminOpen = 0x02;
    private const byte AdminClose = 0x03;
    private const byte SetWpm = 0x02;
    private const byte SetWeighting = 0x03;
    private const byte SetFarnsworth = 0x0d;
    private const byte ClearBuffer = 0x0a;
    private const byte ReadStatus = 0x15;
    private const byte SetMode = 0x0e;
    private const byte SetFirstExtension = 0x10;
    private const byte SetKeyingCompensation = 0x11;
    private const byte SetDahToDitRatio = 0x17;
    private const byte SetBufferedWpm = 0x1c;
    private const byte Prosign = 0x1b;
    private const byte SerialEchoModeBit = 0x04;
    private const byte ContestSpacingModeBit = 0x01;
    private const int MinimumWpm = 5;
    private const int MaximumWpm = 99;
    private const int MaximumSafeMessageBytes = 80;
    private static readonly Encoding Ascii = Encoding.ASCII;
    private static readonly HashSet<char> SupportedCharacters =
        new(" ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789\"'()+,-./:=?@");

    private readonly ICwKeyerTransport _transport;
    private readonly int _resetDelayMilliseconds;
    private readonly bool _hostBufferingEnabled;
    private readonly int _bufferWindow;
    private readonly byte _initialModeRegister;
    private readonly byte _initialWpm;
    private readonly byte _initialWeighting;
    private readonly byte _initialDahToDitRatio;
    private readonly byte _initialKeyingCompensationMilliseconds;
    private readonly byte _initialFirstExtensionMilliseconds;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _bufferPumpLock = new(1, 1);
    private readonly object _bufferSync = new();
    private readonly Queue<BufferedElement> _pendingElements = new();
    private readonly LinkedList<int> _outstandingEchoes = new();
    private readonly CancellationTokenSource _readCancellation = new();
    private Task? _readTask;
    private CwKeyerStatus _status = new(false, false, false, null, 0xc0);
    private int _disposed;
    private int _outstandingElements;
    private int _bufferSendCredits;
    private int _currentWpm;

    public K1elWinKeyDriver(ICwKeyerTransport transport, int resetDelayMilliseconds = 500,
        bool hostBufferingEnabled = false, int extraBuffering = 0,
        bool contestSpacingEnabled = false, byte baseModeRegister = 0x10,
        int initialWpm = 25, int weighting = 50, int dahToDitRatio = 50,
        int keyingCompensationMilliseconds = 0, int firstExtensionMilliseconds = 0)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _resetDelayMilliseconds = resetDelayMilliseconds is >= 0 and <= 5000
            ? resetDelayMilliseconds
            : throw new ArgumentOutOfRangeException(nameof(resetDelayMilliseconds));
        _hostBufferingEnabled = hostBufferingEnabled;
        _bufferWindow = extraBuffering is >= 0 and <= 9
            ? extraBuffering + 1
            : throw new ArgumentOutOfRangeException(nameof(extraBuffering));
        _initialModeRegister = (byte)(baseModeRegister |
            (hostBufferingEnabled ? SerialEchoModeBit : 0) |
            (contestSpacingEnabled ? ContestSpacingModeBit : 0));
        _initialWpm = ValidateByteRange(initialWpm, MinimumWpm, MaximumWpm, nameof(initialWpm));
        _initialWeighting = ValidateByteRange(weighting, 10, 90, nameof(weighting));
        _initialDahToDitRatio = ValidateByteRange(dahToDitRatio, 33, 66, nameof(dahToDitRatio));
        _initialKeyingCompensationMilliseconds = ValidateByteRange(
            keyingCompensationMilliseconds, 0, 255, nameof(keyingCompensationMilliseconds));
        _initialFirstExtensionMilliseconds = ValidateByteRange(
            firstExtensionMilliseconds, 0, 255, nameof(firstExtensionMilliseconds));
        _currentWpm = initialWpm;
    }

    public CwKeyerCapabilities Capabilities { get; } =
        new(MinimumWpm, MaximumWpm, true, true, true, true, MaximumSafeMessageBytes);
    public Version ProtocolVersion { get; private set; } = new(0, 0);
    public CwKeyerStatus Status => Volatile.Read(ref _status);
    public Task Completion => _readTask ?? Task.CompletedTask;
    public event EventHandler<CwKeyerStatus>? StatusChanged;

    public async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await WriteCoreAsync(new byte[] { Admin, AdminReset }, cancellationToken).ConfigureAwait(false);
        if (_resetDelayMilliseconds > 0)
            await Task.Delay(TimeSpan.FromMilliseconds(_resetDelayMilliseconds), cancellationToken).ConfigureAwait(false);
        await WriteCoreAsync(new byte[] { Admin, AdminOpen }, cancellationToken).ConfigureAwait(false);

        byte version = await ReadOneAsync(cancellationToken).ConfigureAwait(false);
        if (version == 0 || version >= 0x80)
            throw new InvalidDataException($"WinKey host-open returned invalid protocol version byte 0x{version:X2}.");
        ProtocolVersion = new(version / 10, version % 10);
        await WriteCoreAsync(new byte[]
        {
            SetMode, _initialModeRegister,
            SetWpm, _initialWpm,
            SetWeighting, _initialWeighting,
            SetFirstExtension, _initialFirstExtensionMilliseconds,
            SetKeyingCompensation, _initialKeyingCompensationMilliseconds,
            SetFarnsworth, _initialWpm,
            SetDahToDitRatio, _initialDahToDitRatio
        }, cancellationToken).ConfigureAwait(false);
        _readTask = ReadLoopAsync(_readCancellation.Token);
    }

    public async ValueTask SetSpeedAsync(int wordsPerMinute, CancellationToken cancellationToken)
    {
        if (wordsPerMinute is < MinimumWpm or > MaximumWpm)
            throw new ArgumentOutOfRangeException(nameof(wordsPerMinute), wordsPerMinute,
                $"WinKey speed must be between {MinimumWpm} and {MaximumWpm} WPM.");
        await WriteAsync(new byte[] { SetWpm, checked((byte)wordsPerMinute) }, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _currentWpm, wordsPerMinute);
    }

    public async ValueTask SendAsync(IEnumerable<CwToken> tokens, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        EncodedMessage encoded = EncodeMessage(tokens);
        if (encoded.Bytes.Length == 0) return;
        if (encoded.Bytes.Length > MaximumSafeMessageBytes)
            throw new ArgumentException($"The encoded WinKey message is {encoded.Bytes.Length} bytes; the safe maximum is {MaximumSafeMessageBytes} bytes.", nameof(tokens));
        if (!_hostBufferingEnabled)
        {
            byte[] bufferedMessage = new byte[encoded.Bytes.Length + 2];
            bufferedMessage[0] = SetBufferedWpm;
            bufferedMessage[1] = checked((byte)Volatile.Read(ref _currentWpm));
            encoded.Bytes.CopyTo(bufferedMessage, 2);
            await WriteAsync(bufferedMessage, cancellationToken).ConfigureAwait(false);
            return;
        }

        lock (_bufferSync)
        {
            bool idle = _pendingElements.Count == 0 && _outstandingElements == 0;
            _pendingElements.Enqueue(new BufferedElement(
                [SetBufferedWpm, checked((byte)Volatile.Read(ref _currentWpm))], 0));
            foreach (byte[] element in encoded.Elements)
                _pendingElements.Enqueue(new BufferedElement(
                    element, element.Length == 3 && element[0] == Prosign ? 2 : 1));
            if (idle) _bufferSendCredits += _bufferWindow;
        }
        await PumpBufferedAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask AbortAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _bufferPumpLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_hostBufferingEnabled)
            {
                lock (_bufferSync)
                {
                    _pendingElements.Clear();
                    _outstandingEchoes.Clear();
                    _outstandingElements = 0;
                    _bufferSendCredits = 0;
                }
            }
            await WriteAsync(new byte[] { ClearBuffer }, cancellationToken).ConfigureAwait(false);
        }
        finally { _bufferPumpLock.Release(); }
    }

    public ValueTask RequestStatusAsync(CancellationToken cancellationToken) =>
        WriteAsync(new byte[] { ReadStatus }, cancellationToken);

    public static byte[] Encode(IEnumerable<CwToken> tokens) => EncodeMessage(tokens).Bytes;

    private static EncodedMessage EncodeMessage(IEnumerable<CwToken> tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        using var output = new MemoryStream();
        var elements = new List<byte[]>();
        foreach (CwToken token in tokens)
        {
            switch (token)
            {
                case CwText text:
                    string normalized = text.Value.ToUpperInvariant();
                    foreach (char character in normalized)
                    {
                        if (!SupportedCharacters.Contains(character))
                            throw new ArgumentException($"Character '{character}' is not supported by the WinKey profile.", nameof(tokens));
                    }
                    byte[] bytes = Ascii.GetBytes(normalized);
                    output.Write(bytes);
                    foreach (byte byteValue in bytes) elements.Add([byteValue]);
                    break;
                case CwProsign prosign:
                    string value = prosign.Value.Trim().ToUpperInvariant();
                    if (value.Length != 2 || value.Any(character => character is < 'A' or > 'Z'))
                        throw new ArgumentException("A WinKey prosign must contain exactly two letters.", nameof(tokens));
                    output.WriteByte(Prosign);
                    output.WriteByte((byte)value[0]);
                    output.WriteByte((byte)value[1]);
                    elements.Add([Prosign, (byte)value[0], (byte)value[1]]);
                    break;
                case null:
                    throw new ArgumentException("CW token collection cannot contain null values.", nameof(tokens));
                default:
                    throw new ArgumentException($"Unsupported CW token type '{token.GetType().Name}'.", nameof(tokens));
            }
        }
        return new EncodedMessage(output.ToArray(), elements);
    }

    private async ValueTask PumpBufferedAsync(CancellationToken cancellationToken)
    {
        await _bufferPumpLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await PumpBufferedCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _bufferPumpLock.Release(); }
    }

    private async ValueTask PumpBufferedCoreAsync(CancellationToken cancellationToken)
    {
        List<BufferedElement> selected = [];
        byte[] batch;
        lock (_bufferSync)
        {
            if (_pendingElements.Count == 0 || Status.BufferAlmostFull) return;

            int credits = _bufferSendCredits;
            using var output = new MemoryStream();
            foreach (BufferedElement element in _pendingElements)
            {
                if (element.EchoCount > 0 && credits == 0) break;
                selected.Add(element);
                output.Write(element.Data);
                if (element.EchoCount > 0) credits--;
            }
            batch = output.ToArray();
        }
        if (batch.Length == 0) return;

        // Commit queue/echo state only after the complete transport write succeeds.
        // Abort and echo processing use the same pump lock, so the selected prefix
        // cannot change while the write is in flight.
        await WriteAsync(batch, cancellationToken).ConfigureAwait(false);
        lock (_bufferSync)
        {
            foreach (BufferedElement element in selected)
            {
                _pendingElements.Dequeue();
                if (element.EchoCount == 0) continue;
                _outstandingElements++;
                _bufferSendCredits--;
                _outstandingEchoes.AddLast(element.EchoCount);
            }
        }
    }

    private async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await WriteCoreAsync(data, cancellationToken).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    private ValueTask WriteCoreAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken) =>
        _transport.WriteAsync(data, cancellationToken);

    private async ValueTask<byte> ReadOneAsync(CancellationToken cancellationToken)
    {
        byte[] oneByte = new byte[1];
        int read = await _transport.ReadAsync(oneByte, cancellationToken).ConfigureAwait(false);
        if (read == 0) throw new EndOfStreamException("CW keyer transport closed while waiting for a response.");
        return oneByte[0];
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[64];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int read = await _transport.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0) return;
                for (int index = 0; index < read; index++)
                    await ProcessInboundByteAsync(buffer[index], cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async ValueTask ProcessInboundByteAsync(byte value, CancellationToken cancellationToken)
    {
        CwKeyerStatus next;
        if ((value & 0xe0) == 0x80)
            next = Status with { SpeedPotOffset = value & 0x1f, RawValue = value };
        else if ((value & 0xf8) == 0xc0)
            next = new CwKeyerStatus(
                Busy: (value & 0x04) != 0,
                BufferAlmostFull: (value & 0x01) != 0,
                BreakIn: (value & 0x02) != 0,
                SpeedPotOffset: Status.SpeedPotOffset,
                RawValue: value);
        else
        {
            // WinKey echoes an element when it leaves the transmit buffer. Use that
            // acknowledgement to maintain the configured host-side lookahead window.
            if (_hostBufferingEnabled)
            {
                await _bufferPumpLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    lock (_bufferSync)
                    {
                        if (_outstandingEchoes.Count > 0)
                        {
                            int remaining = _outstandingEchoes.First!.Value - 1;
                            if (remaining > 0)
                                _outstandingEchoes.First.Value = remaining;
                            else
                            {
                                _outstandingEchoes.RemoveFirst();
                                if (_outstandingElements > 0)
                                {
                                    _outstandingElements--;
                                    _bufferSendCredits++;
                                }
                            }
                        }
                    }
                    await PumpBufferedCoreAsync(cancellationToken).ConfigureAwait(false);
                }
                finally { _bufferPumpLock.Release(); }
            }
            return;
        }

        CwKeyerStatus previous = Interlocked.Exchange(ref _status, next);
        if (previous != next) RaiseStatusChanged(next);
        if (_hostBufferingEnabled && previous.BufferAlmostFull && !next.BufferAlmostFull)
            await PumpBufferedAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _bufferPumpLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _writeLock.WaitAsync().ConfigureAwait(false);
            try { await WriteCoreAsync(new byte[] { Admin, AdminClose }, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException) { }
            finally { _writeLock.Release(); }
        }
        finally
        {
            _bufferPumpLock.Release();
            _readCancellation.Cancel();
            await _transport.DisposeAsync().ConfigureAwait(false);
            if (_readTask is not null)
            {
                try { await _readTask.ConfigureAwait(false); }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
            }
            _readCancellation.Dispose();
        }
    }

    private readonly record struct BufferedElement(byte[] Data, int EchoCount);
    private readonly record struct EncodedMessage(byte[] Bytes, IReadOnlyList<byte[]> Elements);

    private void RaiseStatusChanged(CwKeyerStatus status)
    {
        EventHandler<CwKeyerStatus>? handlers = StatusChanged;
        if (handlers is null) return;
        foreach (EventHandler<CwKeyerStatus> handler in handlers.GetInvocationList())
        {
            try { handler(this, status); }
            catch { /* Consumer callbacks must not terminate protocol processing. */ }
        }
    }

    private static byte ValidateByteRange(int value, int minimum, int maximum, string parameterName) =>
        value >= minimum && value <= maximum
            ? checked((byte)value)
            : throw new ArgumentOutOfRangeException(parameterName, value,
                $"Value must be between {minimum} and {maximum}.");

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed != 0, this);
}
