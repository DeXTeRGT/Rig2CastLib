using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Rig2Cast.WebGui;

public sealed record StationBridgeStart(string SessionId, string Ticket, int TicketExpiresInSeconds, IReadOnlyList<string> Services);
public sealed record StationBridgeServiceStatus(string Service, string State, string? Error = null);
public sealed record StationBridgeStatus(string SessionId, string State, IReadOnlyList<StationBridgeServiceStatus> Services, DateTimeOffset LeaseExpiresAt);

public sealed class StationBridgeCoordinator(StationConfiguration station, TimeProvider clock,
    ILogger<StationBridgeCoordinator> logger) : BackgroundService
{
    private static readonly TimeSpan TicketLifetime = TimeSpan.FromSeconds(30), LeaseLifetime = TimeSpan.FromSeconds(15);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Action<ILogger, string, string, Exception?> Created =
        LoggerMessage.Define<string, string>(LogLevel.Information, new EventId(4200, nameof(Created)),
            "Station Bridge {SessionId} created for {Services}");
    private static readonly Action<ILogger, string, Exception?> Failed =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(4201, nameof(Failed)),
            "Station Bridge {SessionId} failed");
    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _tickets = new(StringComparer.Ordinal);
    private CancellationToken _stopping;

    public StationBridgeStart Start(string owner, string client, bool allowCat, bool allowKeyer,
        CancellationToken ownership)
    {
        Dictionary<string, Target> targets = Targets(allowCat, allowKeyer);
        if (targets.Count == 0) throw new InvalidOperationException("No Station Bridge services are enabled and authorized.");
        DateTimeOffset now = clock.GetUtcNow();
        string id = Guid.NewGuid().ToString("N"), ticket = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var value = new Session(id, owner, client, Hash(ticket), now.Add(TicketLifetime),
            now.Add(TicketLifetime), targets, ownership);
        lock (_gate)
        {
            ExpireLocked(now);
            if (_sessions.Count != 0) throw new InvalidOperationException("A Station Bridge session is already active.");
            _sessions.Add(id, value); _tickets.Add(value.TicketHash, id);
        }
        Created(logger, id, string.Join(", ", targets.Keys), null);
        return new(id, ticket, (int)TicketLifetime.TotalSeconds, targets.Keys.ToArray());
    }

    public StationBridgeStatus Heartbeat(string id, string owner, string client)
    { lock (_gate) { Session s = Owned(id, owner, client); s.LeaseExpiresAt = clock.GetUtcNow().Add(LeaseLifetime); return Status(s); } }
    public StationBridgeStatus GetStatus(string id, string owner, string client)
    { lock (_gate) return Status(Owned(id, owner, client)); }
    public void Stop(string id, string owner, string client)
    { Session s; lock (_gate) { s = Owned(id, owner, client); RemoveLocked(s); } s.Stop.Cancel(); }

    public bool TryConsumeTicket(string ticket, out string id)
    {
        string hash = Hash(ticket);
        lock (_gate)
        {
            if (!_tickets.Remove(hash, out id!)) return false;
            if (!_sessions.TryGetValue(id, out Session? s) || s.TicketHash != hash ||
                s.TicketExpiresAt < clock.GetUtcNow() || s.Stop.IsCancellationRequested) return false;
            s.State = "connected"; return true;
        }
    }

    public async Task RunTunnelAsync(string id, WebSocket socket, CancellationToken aborted)
    {
        Session session;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(id, out session!) || session.SocketAttached)
                throw new InvalidOperationException("The Station Bridge session is no longer available.");
            session.SocketAttached = true;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(aborted, session.Stop.Token, _stopping);
        using var sendLock = new SemaphoreSlim(1, 1);
        try
        {
            await SendText(socket, sendLock, JsonSerializer.Serialize(new { type = "hello", services = session.Targets.Keys }), linked.Token);
            byte[] buffer = new byte[65537];
            while (socket.State == WebSocketState.Open && !linked.IsCancellationRequested)
            {
                WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, linked.Token);
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (!result.EndOfMessage) throw new InvalidDataException("Station Bridge messages must not be fragmented.");
                if (result.MessageType == WebSocketMessageType.Text)
                {
                    Command? command = JsonSerializer.Deserialize<Command>(buffer.AsSpan(0, result.Count), JsonOptions);
                    if (command is null || !session.Targets.TryGetValue(command.Service, out Target? target))
                        throw new InvalidDataException("Invalid Station Bridge control message.");
                    if (command.Type.Equals("connect", StringComparison.OrdinalIgnoreCase))
                        await Connect(target, socket, sendLock, linked.Token);
                    else if (command.Type.Equals("disconnect", StringComparison.OrdinalIgnoreCase)) Disconnect(target);
                    else throw new InvalidDataException("Unknown Station Bridge control message.");
                    continue;
                }
                if (result.MessageType != WebSocketMessageType.Binary || result.Count < 1)
                    throw new InvalidDataException("Invalid Station Bridge data message.");
                Target destination = session.Targets.Values.FirstOrDefault(x => x.Channel == buffer[0])
                    ?? throw new InvalidDataException("Unknown Station Bridge channel.");
                NetworkStream? stream = destination.GetStream();
                if (stream is not null && result.Count > 1) await stream.WriteAsync(buffer.AsMemory(1, result.Count - 1), linked.Token);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (Exception ex) { Failed(logger, id, ex); }
        finally
        {
            lock (_gate) RemoveLocked(session);
            session.Stop.Cancel(); foreach (Target target in session.Targets.Values) target.Close();
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Station Bridge stopped", CancellationToken.None); } catch { }
        }
    }

    private static async Task Connect(Target target, WebSocket socket, SemaphoreSlim sendLock, CancellationToken ct)
    {
        if (target.HasClient) return;
        target.State = "connecting"; target.Error = null;
        TcpClient? tcp = null;
        try
        {
            tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(target.Host, target.Port, ct);
            NetworkStream stream = tcp.GetStream();
            TcpClient attached = tcp;
            if (!target.TryAttach(attached, stream)) { tcp.Dispose(); return; }
            tcp = null;
            target.State = "connected";
            await SendStatus(socket, sendLock, target, ct);
            _ = Relay(target, attached, stream, socket, sendLock, ct);
        }
        catch (Exception ex)
        {
            tcp?.Dispose();
            target.Close(); target.State = "failed"; target.Error = ex.Message;
            await SendStatus(socket, sendLock, target, ct);
        }
    }

    private static async Task Relay(Target target, TcpClient client, NetworkStream stream,
        WebSocket socket, SemaphoreSlim sendLock, CancellationToken ct)
    {
        byte[] buffer = new byte[8193]; buffer[0] = target.Channel;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int count = await stream.ReadAsync(buffer.AsMemory(1), ct); if (count == 0) break;
                await sendLock.WaitAsync(ct); try { await socket.SendAsync(buffer.AsMemory(0, count + 1), WebSocketMessageType.Binary, true, ct); } finally { sendLock.Release(); }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or WebSocketException or OperationCanceledException) { }
        finally
        {
            if (target.Close(client))
            {
                target.State = "waiting-for-client"; target.Error = null;
                if (!ct.IsCancellationRequested) try { await SendStatus(socket, sendLock, target, ct); } catch { }
            }
        }
    }

    private static void Disconnect(Target target) { target.Close(); target.State = "waiting-for-client"; target.Error = null; }
    private static Task SendStatus(WebSocket ws, SemaphoreSlim gate, Target t, CancellationToken ct) =>
        SendText(ws, gate, JsonSerializer.Serialize(new { type = "status", service = t.Name, state = t.State, error = t.Error }), ct);
    private static async Task SendText(WebSocket ws, SemaphoreSlim gate, string text, CancellationToken ct)
    { await gate.WaitAsync(ct); try { await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct); } finally { gate.Release(); } }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken; using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken)) lock (_gate) ExpireLocked(clock.GetUtcNow());
    }

    private Dictionary<string, Target> Targets(bool cat, bool keyer)
    {
        var values = new Dictionary<string, Target>(StringComparer.OrdinalIgnoreCase);
        if (cat && station.Radio.AllowWssCat) values.Add("cat", new("cat", 1, station.Radio.TcpHost!, station.Radio.TcpPort!.Value));
        StationKeyer? wk = station.Keyers.SingleOrDefault(x => x.Enabled && x.AllowWssBridge);
        if (keyer && wk is not null) values.Add("keyer", new("keyer", 2, wk.TcpHost!, wk.TcpPort!.Value));
        return values;
    }
    private Session Owned(string id, string owner, string client) => _sessions.TryGetValue(id, out Session? s) && s.Owner == owner && s.Client == client
        ? s : throw new UnauthorizedAccessException("The Station Bridge session is unavailable or belongs to another browser.");
    private static StationBridgeStatus Status(Session s) => new(s.Id, s.State,
        s.Targets.Values.Select(x => new StationBridgeServiceStatus(x.Name, x.State, x.Error)).ToArray(), s.LeaseExpiresAt);
    private void ExpireLocked(DateTimeOffset now)
    {
        foreach (Session s in _sessions.Values.Where(x => !x.SocketAttached && x.LeaseExpiresAt < now).ToArray())
        { RemoveLocked(s); s.Stop.Cancel(); }
    }
    private void RemoveLocked(Session s)
    { _sessions.Remove(s.Id); _tickets.Remove(s.TicketHash); s.DetachOwnership(); }
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private sealed record Command(string Type, string Service);
    private sealed class Session
    {
        private readonly CancellationTokenRegistration _ownershipRegistration;
        public Session(string id, string owner, string client, string hash, DateTimeOffset ticketAt,
            DateTimeOffset leaseAt, Dictionary<string, Target> targets, CancellationToken ownership)
        {
            Id = id; Owner = owner; Client = client; TicketHash = hash; TicketExpiresAt = ticketAt;
            LeaseExpiresAt = leaseAt; Targets = targets;
            _ownershipRegistration = ownership.Register(
                static state => ((CancellationTokenSource)state!).Cancel(), Stop);
        }
        public string Id { get; } public string Owner { get; } public string Client { get; }
        public string TicketHash { get; } public DateTimeOffset TicketExpiresAt { get; }
        public DateTimeOffset LeaseExpiresAt { get; set; } public Dictionary<string, Target> Targets { get; }
        public CancellationTokenSource Stop { get; } = new(); public bool SocketAttached { get; set; }
        public string State { get; set; } = "waiting-for-bridge";
        public void DetachOwnership() => _ownershipRegistration.Dispose();
    }
    private sealed class Target(string name, byte channel, string host, int port)
    {
        public string Name { get; } = name; public byte Channel { get; } = channel; public string Host { get; } = host; public int Port { get; } = port;
        private readonly object _connectionGate = new();
        private TcpClient? _client; private NetworkStream? _stream;
        public string State = "waiting-for-client"; public string? Error;
        public bool HasClient { get { lock (_connectionGate) return _client is not null; } }
        public NetworkStream? GetStream() { lock (_connectionGate) return _stream; }
        public bool TryAttach(TcpClient client, NetworkStream stream)
        { lock (_connectionGate) { if (_client is not null) return false; _client = client; _stream = stream; return true; } }
        public bool Close(TcpClient? expected = null)
        {
            TcpClient? removed;
            lock (_connectionGate)
            {
                if (expected is not null && !ReferenceEquals(_client, expected)) return false;
                removed = _client; _client = null; _stream = null;
            }
            removed?.Dispose(); return true;
        }
    }
}
