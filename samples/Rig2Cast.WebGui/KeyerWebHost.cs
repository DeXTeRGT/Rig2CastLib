using System.Globalization;
using Rig2Cast.Abstractions.Radios;
using Rig2Cast.Keyers;

namespace Rig2Cast.WebGui;

public sealed record KeyerStatus(
    string Id,
    string DisplayName,
    string ModelId,
    bool Connected,
    bool AllowControl,
    int WordsPerMinute,
    Version? ProtocolVersion,
    CwKeyerCapabilities? Capabilities,
    CwKeyerStatus? Status,
    string? Error,
    DateTimeOffset ObservedAt,
    bool ReservedForStationBridge = false);

public sealed record KeyerTokenRequest(string Type, string Value);
public sealed record KeyerSendRequest(IReadOnlyList<KeyerTokenRequest> Tokens);
public sealed record KeyerSpeedRequest(int WordsPerMinute);
public sealed record KeyerMemoriesRequest(IReadOnlyList<string?> Memories);

public sealed class KeyerWebHost : BackgroundService
{
    private readonly CwKeyerDriverCatalog _catalog = new();
    private readonly Dictionary<string, KeyerSession> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public KeyerWebHost(StationConfiguration station)
    {
        _catalog.Register(new K1elWinKeyDriverFactory());
        foreach (StationKeyer configuration in station.Keyers.Where(item => item.Enabled))
            _sessions.Add(configuration.Id, configuration.AllowWssBridge
                ? KeyerSession.Reserved(configuration, _catalog.Find(configuration.ModelId))
                : new KeyerSession(configuration, _catalog.Find(configuration.ModelId)));
    }

    public object GetConfiguration() => new
    {
        showKeyerGui = _sessions.Count != 0,
        models = _catalog.Models,
        keyers = GetKeyers()
    };

    public IReadOnlyList<KeyerStatus> GetKeyers() => _sessions.Values.Select(session => session.Status).ToArray();
    public KeyerStatus GetKeyer(string id) => Find(id).Status;

    public Task SetSpeedAsync(string id, int wordsPerMinute, CancellationToken cancellationToken) =>
        FindControllable(id).SetSpeedAsync(wordsPerMinute, cancellationToken);

    public Task SendAsync(string id, KeyerSendRequest request, RadioMode radioMode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (radioMode is not (RadioMode.Cw or RadioMode.CwReverse))
            throw new InvalidOperationException("CW transmission requires radio mode CWU or CWR.");
        if (request.Tokens is null || request.Tokens.Count == 0)
            throw new ArgumentException("At least one CW text or prosign token is required.", nameof(request));
        CwToken[] tokens = request.Tokens.Select(ToToken).ToArray();
        return FindControllable(id).ExecuteAsync((driver, commandToken) => driver.SendAsync(tokens, commandToken), cancellationToken);
    }

    public Task AbortAsync(string id, CancellationToken cancellationToken) =>
        FindControllable(id).ExecuteAsync((driver, commandToken) => driver.AbortAsync(commandToken), cancellationToken);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(
        _sessions.Values.Where(session => session.Configuration.AutoConnect && !session.Configuration.AllowWssBridge)
            .Select(session => session.RunAsync(stoppingToken)));

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        foreach (KeyerSession session in _sessions.Values) await session.DisposeAsync().ConfigureAwait(false);
    }

    private static CwToken ToToken(KeyerTokenRequest token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return token.Type.Trim().ToLowerInvariant() switch
        {
            "text" => new CwText(token.Value ?? string.Empty),
            "prosign" => new CwProsign(token.Value ?? string.Empty),
            _ => throw new ArgumentException($"Unknown CW token type '{token.Type}'.")
        };
    }

    private KeyerSession Find(string id) => _sessions.TryGetValue(id, out KeyerSession? session)
        ? session : throw new KeyNotFoundException($"CW keyer '{id}' is not configured.");

    private KeyerSession FindControllable(string id)
    {
        KeyerSession session = Find(id);
        if (session.Configuration.AllowWssBridge)
            throw new InvalidOperationException($"CW keyer '{id}' is reserved for Station Bridge.");
        if (!session.Configuration.AllowControl)
            throw new UnauthorizedAccessException($"CW keyer '{id}' is read-only.");
        return session;
    }

    private sealed class KeyerSession(StationKeyer configuration, ICwKeyerDriverFactory factory) : IAsyncDisposable
    {
        private readonly SemaphoreSlim _connectionGate = new(1, 1);
        private ICwKeyer? _driver;
        private KeyerStatus _status = new(configuration.Id, configuration.DisplayName, configuration.ModelId,
            false, configuration.AllowControl, configuration.DefaultWpm, null, null, null, null, DateTimeOffset.MinValue);

        public StationKeyer Configuration => configuration;
        public KeyerStatus Status => Volatile.Read(ref _status);

        public static KeyerSession Reserved(StationKeyer configuration, ICwKeyerDriverFactory factory)
        {
            var session = new KeyerSession(configuration, factory);
            session.Update(session.Status with
            {
                AllowControl = false,
                Error = "Reserved for Station Bridge",
                ObservedAt = DateTimeOffset.UtcNow,
                ReservedForStationBridge = true
            });
            return session;
        }

        public async Task RunAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ConnectAsync(stoppingToken).ConfigureAwait(false);
                    await Driver.Completion.WaitAsync(stoppingToken).ConfigureAwait(false);
                    if (!stoppingToken.IsCancellationRequested)
                        throw new EndOfStreamException("CW keyer connection closed.");
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception error)
                {
                    Update(Status with { Connected = false, Error = error.Message, ObservedAt = DateTimeOffset.UtcNow });
                    await DisconnectAsync().ConfigureAwait(false);
                    try { await Task.Delay(2000, stoppingToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }

        public async Task SetSpeedAsync(int wordsPerMinute, CancellationToken cancellationToken)
        {
            await ExecuteAsync((driver, commandToken) => driver.SetSpeedAsync(wordsPerMinute, commandToken), cancellationToken).ConfigureAwait(false);
            Update(Status with { WordsPerMinute = wordsPerMinute, Error = null, ObservedAt = DateTimeOffset.UtcNow });
        }

        public async Task ExecuteAsync(Func<ICwKeyer, CancellationToken, ValueTask> command, CancellationToken cancellationToken)
        {
            await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(configuration.ResponseTimeoutMilliseconds);
                await command(Driver, timeout.Token).ConfigureAwait(false);
                Update(Status with { Error = null, ObservedAt = DateTimeOffset.UtcNow });
            }
            finally { _connectionGate.Release(); }
        }

        private async Task ConnectAsync(CancellationToken cancellationToken)
        {
            await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_driver is not null) return;
                ICwKeyerTransport transport = configuration.Transport.Equals("Tcp", StringComparison.OrdinalIgnoreCase)
                    ? new TcpCwKeyerTransport(configuration.TcpHost!, configuration.TcpPort!.Value)
                    : new SerialCwKeyerTransport(configuration.SerialPort!, configuration.BaudRate);
                Dictionary<string, string> settings = new(configuration.Settings, StringComparer.OrdinalIgnoreCase)
                {
                    ["defaultWpm"] = configuration.DefaultWpm.ToString(CultureInfo.InvariantCulture),
                    ["hostBufferingEnabled"] = configuration.HostBufferingEnabled.ToString(CultureInfo.InvariantCulture),
                    ["extraBuffering"] = configuration.ExtraBuffering.ToString(CultureInfo.InvariantCulture),
                    ["contestSpacingEnabled"] = configuration.ContestSpacingEnabled.ToString(CultureInfo.InvariantCulture),
                    ["weighting"] = configuration.Weighting.ToString(CultureInfo.InvariantCulture),
                    ["dahToDitRatio"] = configuration.DahToDitRatio.ToString(CultureInfo.InvariantCulture),
                    ["keyingCompensationMilliseconds"] = configuration.KeyingCompensationMilliseconds.ToString(CultureInfo.InvariantCulture),
                    ["firstExtensionMilliseconds"] = configuration.FirstExtensionMilliseconds.ToString(CultureInfo.InvariantCulture)
                };
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(configuration.ResponseTimeoutMilliseconds);
                _driver = await factory.OpenAsync(transport, settings, timeout.Token).ConfigureAwait(false);
                _driver.StatusChanged += OnStatusChanged;
                Update(Status with
                {
                    Connected = true,
                    ProtocolVersion = _driver.ProtocolVersion,
                    Capabilities = _driver.Capabilities,
                    Status = _driver.Status,
                    Error = null,
                    ObservedAt = DateTimeOffset.UtcNow
                });
                await _driver.RequestStatusAsync(timeout.Token).ConfigureAwait(false);
            }
            finally { _connectionGate.Release(); }
        }

        private void OnStatusChanged(object? sender, CwKeyerStatus status) =>
            Update(Status with { Connected = true, Status = status, Error = null, ObservedAt = DateTimeOffset.UtcNow });

        private ICwKeyer Driver => _driver ?? throw new InvalidOperationException($"CW keyer '{configuration.Id}' is disconnected.");
        private void Update(KeyerStatus value) => Volatile.Write(ref _status, value);

        private async Task DisconnectAsync()
        {
            ICwKeyer? driver = Interlocked.Exchange(ref _driver, null);
            if (driver is null) return;
            driver.StatusChanged -= OnStatusChanged;
            await driver.DisposeAsync().ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            await DisconnectAsync().ConfigureAwait(false);
            _connectionGate.Dispose();
        }
    }
}
