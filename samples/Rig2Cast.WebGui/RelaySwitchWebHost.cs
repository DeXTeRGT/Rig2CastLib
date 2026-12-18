using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace Rig2Cast.WebGui;

public sealed record RelaySwitchRelayStatus(
    int Number, int? MacroNumber, string Caption, string Mode, bool RequireConfirmation,
    string? ConfirmationMessage, bool DesiredOn, bool ConfirmedOn);

public sealed record RelaySwitchStatus(
    string Id, string DisplayName, bool Connected, bool ShowAllOff,
    bool AllOffRequireConfirmation, ulong DesiredMask, ulong ConfirmedMask,
    int OutputCount, bool Exclusive, string? Error, string? LastResponse,
    string? CommandMessage, bool CommandBlocked,
    DateTimeOffset ObservedAt, IReadOnlyList<RelaySwitchRelayStatus> Relays);

public sealed class RelaySwitchWebHost : BackgroundService
{
    private readonly Dictionary<string, RelaySwitchSession> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public RelaySwitchWebHost(StationConfiguration station)
    {
        foreach (StationRelaySwitch configuration in station.RelaySwitches.Where(item => item.Enabled))
            _sessions.Add(configuration.Id, new RelaySwitchSession(configuration));
    }

    public IReadOnlyList<RelaySwitchStatus> GetSwitches() =>
        _sessions.Values.Select(session => session.Status).ToArray();

    public RelaySwitchStatus GetSwitch(string id) => Find(id).Status;

    public Task SetRelayAsync(string id, int number, bool enabled, Func<bool> browserPttActive,
        CancellationToken cancellationToken) =>
        Find(id).SetRelayAsync(number, enabled, browserPttActive, cancellationToken);

    public Task PulseAsync(string id, int number, Func<bool> browserPttActive,
        CancellationToken cancellationToken) =>
        Find(id).PulseAsync(number, browserPttActive, cancellationToken);

    public Task MacroAsync(string id, int number, Func<bool> browserPttActive,
        CancellationToken cancellationToken) =>
        Find(id).MacroAsync(number, browserPttActive, cancellationToken);

    public Task AllOffAsync(string id, Func<bool> browserPttActive, CancellationToken cancellationToken) =>
        Find(id).AllOffAsync(browserPttActive, cancellationToken);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(
        _sessions.Values.Where(session => session.Configuration.AutoConnect)
            .Select(session => session.RunAsync(stoppingToken)));

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        foreach (RelaySwitchSession session in _sessions.Values)
            await session.DisposeAsync().ConfigureAwait(false);
    }

    private RelaySwitchSession Find(string id) => _sessions.TryGetValue(id, out RelaySwitchSession? session)
        ? session : throw new KeyNotFoundException($"Relay switch '{id}' is not configured.");

    private sealed class RelaySwitchSession(StationRelaySwitch configuration) : IAsyncDisposable
    {
        private readonly SemaphoreSlim _ioGate = new(1, 1);
        private TcpClient? _client;
        private StreamReader? _reader;
        private StreamWriter? _writer;
        private RelaySwitchStatus _status = CreateInitialStatus(configuration);

        public StationRelaySwitch Configuration => configuration;
        public RelaySwitchStatus Status => Volatile.Read(ref _status);

        public async Task RunAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ConnectAsync(stoppingToken).ConfigureAwait(false);
                    while (!stoppingToken.IsCancellationRequested)
                    {
                        await QueryStatusAsync(stoppingToken).ConfigureAwait(false);
                        await Task.Delay(configuration.PollIntervalMilliseconds, stoppingToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception error)
                {
                    Update(Status with { Connected = false, Error = error.Message, ObservedAt = DateTimeOffset.UtcNow });
                    await DisconnectAsync().ConfigureAwait(false);
                    try { await Task.Delay(configuration.ReconnectDelayMilliseconds, stoppingToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }

        public Task SetRelayAsync(int number, bool enabled, Func<bool> browserPttActive,
            CancellationToken cancellationToken)
        {
            _ = FindRelay(number, "Latch");
            return ExecuteChangingCommandAsync($"R{number} {(enabled ? "ON" : "OFF")}", browserPttActive, cancellationToken);
        }

        public Task PulseAsync(int number, Func<bool> browserPttActive, CancellationToken cancellationToken)
        {
            _ = FindRelay(number, "Pulse");
            return ExecuteChangingCommandAsync($"R{number} PULSE", browserPttActive, cancellationToken);
        }

        public Task MacroAsync(int number, Func<bool> browserPttActive, CancellationToken cancellationToken)
        {
            if (!configuration.Relays.Any(relay => relay.Mode.Equals("Macro", StringComparison.OrdinalIgnoreCase) &&
                    (relay.MacroNumber ?? relay.Number) == number))
                throw new KeyNotFoundException($"Macro {number} is not configured on switch '{configuration.Id}'.");
            return ExecuteChangingCommandAsync($"MACRO {number}", browserPttActive, cancellationToken);
        }

        public Task AllOffAsync(Func<bool> browserPttActive, CancellationToken cancellationToken)
        {
            if (!configuration.ShowAllOff)
                throw new InvalidOperationException($"ALL OFF is disabled for relay switch '{configuration.Id}'.");
            return ExecuteChangingCommandAsync("ALLOFF", browserPttActive, cancellationToken);
        }

        private StationRelay FindRelay(int number, string mode) =>
            configuration.Relays.FirstOrDefault(relay => relay.Number == number &&
                relay.Mode.Equals(mode, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"{mode} relay {number} is not configured on switch '{configuration.Id}'.");

        private async Task ConnectAsync(CancellationToken cancellationToken)
        {
            await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_client is not null) return;
                var client = new TcpClient { NoDelay = true };
                using var timeout = CreateTimeout(cancellationToken);
                await client.ConnectAsync(configuration.Host, configuration.Port, timeout.Token).ConfigureAwait(false);
                NetworkStream stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.ASCII, false, 256, leaveOpen: true);
                var writer = new StreamWriter(stream, Encoding.ASCII, 256, leaveOpen: true)
                { NewLine = "\n", AutoFlush = true };
                _client = client;
                _reader = reader;
                _writer = writer;
                string greeting = await ReadLineAsync(reader, timeout.Token).ConfigureAwait(false);
                if (!greeting.Equals("OK READY", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Unexpected relay switch greeting: {greeting}");
                Update(Status with { Connected = true, Error = null, LastResponse = greeting, ObservedAt = DateTimeOffset.UtcNow });
            }
            catch
            {
                await DisconnectCoreAsync().ConfigureAwait(false);
                throw;
            }
            finally { _ioGate.Release(); }
        }

        private async Task QueryStatusAsync(CancellationToken cancellationToken)
        {
            // Routine polling never queues ahead of an operator command.
            if (!await _ioGate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
            try { await QueryStatusCoreAsync(cancellationToken).ConfigureAwait(false); }
            finally { _ioGate.Release(); }
        }

        private async Task ExecuteChangingCommandAsync(string command, Func<bool> browserPttActive,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(browserPttActive);
            await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureConnected();
                if (browserPttActive())
                    throw new InvalidOperationException("Relay switching is inhibited while browser PTT is active.");
                string response = await ExchangeCoreAsync(command, cancellationToken).ConfigureAwait(false);
                if (response.StartsWith("ERR", StringComparison.OrdinalIgnoreCase))
                {
                    Update(Status with { CommandMessage = response, CommandBlocked = true,
                        LastResponse = response, ObservedAt = DateTimeOffset.UtcNow });
                    throw new InvalidOperationException($"Relay switch rejected '{command}': {response}");
                }
                if (!response.StartsWith("OK", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Unexpected relay switch response: {response}");
                bool held = response.StartsWith("OK HELD INHIBIT", StringComparison.OrdinalIgnoreCase);
                Update(Status with { LastResponse = response, Error = null,
                    CommandMessage = held ? response : null, CommandBlocked = held,
                    ObservedAt = DateTimeOffset.UtcNow });
                await QueryStatusCoreAsync(cancellationToken).ConfigureAwait(false);
                if (held)
                    throw new InvalidOperationException($"Relay switch held '{command}' because its inhibit input is active.");
            }
            finally { _ioGate.Release(); }
        }

        private async Task QueryStatusCoreAsync(CancellationToken cancellationToken)
        {
            string response = await ExchangeCoreAsync("STATUS", cancellationToken).ConfigureAwait(false);
            RelaySwitchStatus parsed = ParseStatus(response);
            Update(parsed);
        }

        private async Task<string> ExchangeCoreAsync(string command, CancellationToken cancellationToken)
        {
            EnsureConnected();
            using var timeout = CreateTimeout(cancellationToken);
            await _writer!.WriteLineAsync(command.AsMemory(), timeout.Token).ConfigureAwait(false);
            return await ReadLineAsync(_reader!, timeout.Token).ConfigureAwait(false);
        }

        private RelaySwitchStatus ParseStatus(string response)
        {
            if (!response.StartsWith("STATE ", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Unexpected relay switch status: {response}");
            Dictionary<string, string> fields = response[6..].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(token => token.Split('=', 2))
                .Where(parts => parts.Length == 2)
                .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.OrdinalIgnoreCase);
            ulong desired = ParseHex(fields, "DESIRED");
            ulong confirmed = ParseHex(fields, "CONFIRMED");
            int outputs = int.Parse(Required(fields, "OUTPUTS"), CultureInfo.InvariantCulture);
            bool exclusive = Required(fields, "EXCLUSIVE") switch
            {
                "0" => false,
                "1" => true,
                string value => throw new InvalidDataException($"Invalid EXCLUSIVE value '{value}'.")
            };
            int highestConfigured = configuration.Relays
                .Where(relay => !relay.Mode.Equals("Macro", StringComparison.OrdinalIgnoreCase))
                .Select(relay => relay.Number).DefaultIfEmpty().Max();
            if (outputs < highestConfigured)
                throw new InvalidDataException($"Relay switch reports {outputs} outputs, but relay {highestConfigured} is configured.");
            RelaySwitchRelayStatus[] relays = configuration.Relays.Select(relay => new RelaySwitchRelayStatus(
                relay.Number, relay.MacroNumber, relay.Caption, relay.Mode, relay.RequireConfirmation, relay.ConfirmationMessage,
                !relay.Mode.Equals("Macro", StringComparison.OrdinalIgnoreCase) && (desired & (1UL << (relay.Number - 1))) != 0,
                !relay.Mode.Equals("Macro", StringComparison.OrdinalIgnoreCase) && (confirmed & (1UL << (relay.Number - 1))) != 0)).ToArray();
            return new RelaySwitchStatus(configuration.Id, configuration.DisplayName, true,
                configuration.ShowAllOff, configuration.AllOffRequireConfirmation, desired, confirmed,
                outputs, exclusive, null, response, Status.CommandMessage, Status.CommandBlocked,
                DateTimeOffset.UtcNow, relays);
        }

        private static ulong ParseHex(Dictionary<string, string> fields, string name)
        {
            string value = Required(fields, name);
            if (!value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                !ulong.TryParse(value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong result))
                throw new InvalidDataException($"Invalid {name} mask '{value}'.");
            return result;
        }

        private static string Required(Dictionary<string, string> fields, string name) =>
            fields.TryGetValue(name, out string? value) ? value
            : throw new InvalidDataException($"Relay switch status is missing {name}.");

        private CancellationTokenSource CreateTimeout(CancellationToken cancellationToken)
        {
            var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(configuration.ResponseTimeoutMilliseconds);
            return timeout;
        }

        private static async Task<string> ReadLineAsync(StreamReader reader, CancellationToken cancellationToken)
        {
            string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null) throw new EndOfStreamException("Relay switch closed the TCP connection.");
            if (line.Length > 512) throw new InvalidDataException("Relay switch response exceeds 512 characters.");
            return line.Trim();
        }

        private void EnsureConnected()
        {
            if (_client is null || _reader is null || _writer is null)
                throw new InvalidOperationException($"Relay switch '{configuration.Id}' is disconnected.");
        }

        private void Update(RelaySwitchStatus value) => Volatile.Write(ref _status, value);

        private async Task DisconnectAsync()
        {
            await _ioGate.WaitAsync().ConfigureAwait(false);
            try { await DisconnectCoreAsync().ConfigureAwait(false); }
            finally { _ioGate.Release(); }
        }

        private async ValueTask DisconnectCoreAsync()
        {
            StreamWriter? writer = Interlocked.Exchange(ref _writer, null);
            StreamReader? reader = Interlocked.Exchange(ref _reader, null);
            TcpClient? client = Interlocked.Exchange(ref _client, null);
            if (writer is not null) await writer.DisposeAsync().ConfigureAwait(false);
            reader?.Dispose();
            client?.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            await DisconnectAsync().ConfigureAwait(false);
            _ioGate.Dispose();
        }

        private static RelaySwitchStatus CreateInitialStatus(StationRelaySwitch item) => new(
            item.Id, item.DisplayName, false, item.ShowAllOff, item.AllOffRequireConfirmation,
            0, 0, 0, false, null, null, null, false, DateTimeOffset.MinValue,
            item.Relays.Select(relay => new RelaySwitchRelayStatus(relay.Number, relay.MacroNumber, relay.Caption,
                relay.Mode, relay.RequireConfirmation, relay.ConfirmationMessage, false, false)).ToArray());
    }
}
