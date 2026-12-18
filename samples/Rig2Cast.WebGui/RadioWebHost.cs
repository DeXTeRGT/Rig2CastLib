using System.Net;
using System.Net.WebSockets;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rig2Cast.Abstractions.Capabilities;
using Rig2Cast.Abstractions.Controls;
using Rig2Cast.Abstractions.Drivers;
using Rig2Cast.Abstractions.Meters;
using Rig2Cast.Abstractions.Radios;
using Rig2Cast.Abstractions.Security;
using Rig2Cast.Abstractions.Sessions;
using Rig2Cast.Abstractions.Transports;
using Rig2Cast.Core.Drivers;
using Rig2Cast.Drivers.Elecraft.K3Family;
using Rig2Cast.Drivers.Icom.Ic7300;
using Rig2Cast.Drivers.Icom.Ic7600;
using Rig2Cast.Drivers.Xiegu.G90;
using Rig2Cast.Drivers.Yaesu.Ftdx10;
using Rig2Cast.Drivers.Yaesu.Protocol;
using Rig2Cast.Runtime.Sessions;
using Rig2Cast.Simulator;
using Rig2Cast.Transports.Serial;
using Rig2Cast.Transports.Tcp;

namespace Rig2Cast.WebGui;

public sealed record ConnectRequest(
    string ClientId,
    string ModelId,
    string Transport,
    string? SerialPort,
    int? BaudRate,
    string? TcpHost,
    int? TcpPort,
    IReadOnlyDictionary<string, string>? Settings,
    bool EnableWrites = false,
    string ModeRestrictions = "Enforce");

public sealed record DoubleValue(double Value);

public sealed class RadioWebHost : IAsyncDisposable
{
    private static readonly TimeSpan WebTransmitLeaseDuration = TimeSpan.FromSeconds(10);
    private readonly RadioDriverCatalog _catalog = new();
    private readonly SystemSerialPortDiscovery _ports = new();
    private readonly SemaphoreSlim _registryGate = new(1, 1);
    private readonly Dictionary<string, RadioEntry> _radios = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _radioIdsByEndpoint = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _serverAllowsWrites;
    private readonly StationConfiguration _station;
    private readonly SemaphoreSlim _powerGate = new(1, 1);
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public RadioWebHost(IConfiguration configuration, StationConfiguration station)
    {
        _station = station;
        _serverAllowsWrites = configuration.GetValue("Rig2Cast:AllowWrites", false);
        _catalog.Register(new Ftdx10DriverFactory());
        _catalog.Register(new ElecraftK3DriverFactory());
        _catalog.Register(new Ic7300DriverFactory());
        _catalog.Register(new Ic7600DriverFactory());
        _catalog.Register(new G90DriverFactory());
    }

    public object GetStatus()
    {
        _registryGate.Wait();
        try
        {
            return new
            {
                activeRadios = _radios.Count,
                serverAllowsWrites = _serverAllowsWrites,
                pttAvailable = true,
                rawCatAvailable = false,
                station = _station.IsLocked ? new
                {
                    locked = true,
                    _station.Station.Id,
                    _station.Station.DisplayName,
                    audioAllowMicrophone = _station.Audio.AllowMicrophone && _station.Access.AllowAudioTransmit,
                    powerControlAvailable = _serverAllowsWrites && _station.Access.AllowRadioWrites &&
                        _station.Radio.AllowPowerControl &&
                        _station.Radio.ModelId.Equals(Ftdx10CatProfile.ModelId, StringComparison.OrdinalIgnoreCase),
                    catBridgeAvailable = _station.Radio.AllowWssCat,
                    keyerBridgeAvailable = _station.Keyers.Any(item => item.Enabled && item.AllowWssBridge),
                    keyerBridgeId = _station.Keyers.SingleOrDefault(item => item.Enabled && item.AllowWssBridge)?.Id,
                    remoteFrequencyRanges = _station.RemoteFrequencyPolicy.AllowedRanges,
                    presentation = _station.Presentation
                } : null
            };
        }
        finally { _registryGate.Release(); }
    }

    public object GetModels() => _catalog.Models
        .Where(item => !_station.IsLocked || item.Model.Id.Equals(_station.Radio.ModelId, StringComparison.OrdinalIgnoreCase))
        .Select(item => new
    {
        id = item.Model.Id,
        item.Model.Manufacturer,
        item.Model.Model,
        transports = item.Model.SupportedTransports,
        baudRates = item.Model.SupportedBaudRates,
        item.Model.DefaultBaudRate,
        connectionSettings = item.Model.ConnectionSettings,
        simulatorAvailable = item.Model.Id.Equals(Ftdx10CatProfile.ModelId, StringComparison.OrdinalIgnoreCase)
    });

    public IReadOnlyList<SerialPortDescriptor> GetSerialPorts() => _station.IsLocked ? [] : _ports.GetPorts();

    public async Task<object> GetPowerStateAsync(CancellationToken cancellationToken)
    {
        EnsurePowerControlAllowed();
        await _powerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string response = await WithPowerProtocolAsync(protocol => protocol.QueryAsync(
                "PS", "PS", candidate => candidate is "PS0;" or "PS1;", cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            return new { poweredOn = response == "PS1;" };
        }
        finally { _powerGate.Release(); }
    }

    public async Task<object> SetPowerStateAsync(bool poweredOn, CancellationToken cancellationToken)
    {
        EnsurePowerControlAllowed();
        await _powerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WithPowerProtocolAsync(async protocol =>
            {
                string command = poweredOn ? "PS1" : "PS0";
                await protocol.SendAsync(command, cancellationToken).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                await protocol.SendAsync(command, cancellationToken).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);
            return new { poweredOn };
        }
        finally { _powerGate.Release(); }
    }

    private void EnsurePowerControlAllowed()
    {
        if (!_serverAllowsWrites || !_station.Access.AllowRadioWrites || !_station.Radio.AllowPowerControl ||
            !_station.Radio.ModelId.Equals(Ftdx10CatProfile.ModelId, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Radio power control is disabled by station policy.");
    }

    private async Task<T> WithPowerProtocolAsync<T>(
        Func<YaesuAsciiProtocol, ValueTask<T>> operation, CancellationToken cancellationToken)
    {
        ConnectRequest request = _station.RadioRequest("power-control");
        RadioModelRegistration registration = _catalog.Find(request.ModelId);
        RadioTransportKind kind = Enum.Parse<RadioTransportKind>(request.Transport, true);
        Func<IRadioTransport> factory = kind switch
        {
            RadioTransportKind.Serial => CreateSerialTransport(registration.Model, request),
            RadioTransportKind.Tcp => CreateTcpTransport(request),
            _ => throw new NotSupportedException("Power control requires a serial or TCP CAT transport.")
        };
        await using IRadioTransport transport = factory();
        await transport.ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using var protocol = new YaesuAsciiProtocol(transport, TimeSpan.FromSeconds(2));
        return await operation(protocol).ConfigureAwait(false);
    }

    public object GetRadios()
    {
        _registryGate.Wait();
        try { return _radios.Values.Select(ProjectRadio).ToArray(); }
        finally { _registryGate.Release(); }
    }

    public async Task<WebConnectionResult> ConnectOrAttachAsync(ConnectRequest request, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        if (_station.IsLocked) request = _station.RadioRequest(request.ClientId);
        await _registryGate.WaitAsync(cancellationToken);
        try
        {
            RadioModelRegistration registration = _catalog.Find(request.ModelId);
            RadioTransportKind transportKind = Enum.Parse<RadioTransportKind>(request.Transport, true);
            string endpointKey = GetEndpointKey(registration.Model, transportKind, request);
            if (_radioIdsByEndpoint.TryGetValue(endpointKey, out string? existingRadioId))
            {
                RadioEntry existing = _radios[existingRadioId];
                ClientAttachment attachment = Attach(existing, request.ClientId);
                return await ConnectionResultAsync(existing, attachment, true, cancellationToken);
            }

            RadioEntry? created = null;
            try
            {
                ManagedRadio radio = await OpenRadioAsync(registration, transportKind, request, cancellationToken);
                string radioId = $"radio-{Guid.NewGuid():N}";
                bool ownerCanWrite = _serverAllowsWrites && request.EnableWrites;
                created = new RadioEntry(
                    radioId, endpointKey, EndpointDisplay(transportKind, request), registration.Model.Id,
                    registration.Model.Manufacturer, registration.Model.Model, transportKind, radio,
                    _station.IsLocked ? "station-service" : request.ClientId, ownerCanWrite, _station.IsLocked);
                ClientAttachment attachment = Attach(created, request.ClientId);
                _radios.Add(radioId, created);
                _radioIdsByEndpoint.Add(endpointKey, radioId);
                return await ConnectionResultAsync(created, attachment, false, cancellationToken);
            }
            catch
            {
                if (created is not null) await created.DisposeAsync();
                throw;
            }
        }
        finally { _registryGate.Release(); }
    }

    public async Task EnsureStationStartedAsync(CancellationToken cancellationToken)
    {
        if (!_station.IsLocked) return;
        ConnectRequest request = _station.RadioRequest("station-service");
        await _registryGate.WaitAsync(cancellationToken);
        try
        {
            RadioModelRegistration registration = _catalog.Find(request.ModelId);
            RadioTransportKind transportKind = Enum.Parse<RadioTransportKind>(request.Transport, true);
            string endpointKey = GetEndpointKey(registration.Model, transportKind, request);
            if (_radioIdsByEndpoint.ContainsKey(endpointKey)) return;
            ManagedRadio radio = await OpenRadioAsync(registration, transportKind, request, cancellationToken);
            string radioId = $"station-{_station.Station.Id}";
            var entry = new RadioEntry(radioId, endpointKey, EndpointDisplay(transportKind, request),
                registration.Model.Id, registration.Model.Manufacturer, registration.Model.Model,
                transportKind, radio, "station-service",
                _serverAllowsWrites && _station.Access.AllowRadioWrites, true);
            _radios.Add(radioId, entry);
            _radioIdsByEndpoint.Add(endpointKey, radioId);
        }
        finally { _registryGate.Release(); }
    }

    private static ClientAttachment Attach(RadioEntry entry, string clientId)
    {
        if (entry.Attachments.TryGetValue(clientId, out ClientAttachment? current)) return current;
        bool owner = StringComparer.Ordinal.Equals(clientId, entry.OwnerClientId);
        bool stationOperator = entry.StationManaged && entry.OwnerCanWrite && entry.OperatorClientId is null;
        ClientRole role = (owner || stationOperator) && entry.OwnerCanWrite ? ClientRole.Operator : ClientRole.Observer;
        if (stationOperator) entry.OperatorClientId = clientId;
        IRadioSession session;
        try
        {
            session = entry.Radio.OpenSession(
                new ClientIdentity(clientId, role == ClientRole.Operator ? "Web station operator" : "Web observer"), role);
        }
        catch
        {
            if (stationOperator) entry.OperatorClientId = null;
            throw;
        }
        var attachment = new ClientAttachment(clientId, session, owner || stationOperator, role);
        entry.Attachments.Add(clientId, attachment);
        return attachment;
    }

    private static async Task<WebConnectionResult> ConnectionResultAsync(
        RadioEntry entry, ClientAttachment attachment, bool attachedExisting, CancellationToken cancellationToken) => new(
        entry.RadioId,
        attachedExisting ? "attached" : "opened",
        attachment.Role,
        attachment.IsOwner && !entry.StationManaged,
        attachment.Role == ClientRole.Observer,
        entry.StationManaged && attachment.Role == ClientRole.Operator
            ? "Attached to the locked station with operator access."
            : attachedExisting
            ? "This physical radio is already open. This page was attached to the existing connection read-only."
            : attachment.Role == ClientRole.Operator
                ? "The radio was opened and this page has operator access."
                : "The radio was opened read-only by server or connection policy.",
        await attachment.Session.GetSnapshotAsync(cancellationToken));

    public async Task DetachAsync(string radioId, string clientId)
    {
        ClientAttachment? attachment;
        await _registryGate.WaitAsync();
        try
        {
            RadioEntry entry = FindRadio(radioId);
            if (!entry.Attachments.Remove(clientId, out attachment))
                throw new KeyNotFoundException("This browser is not attached to that radio.");
            if (StringComparer.Ordinal.Equals(entry.OperatorClientId, clientId)) entry.OperatorClientId = null;
        }
        finally { _registryGate.Release(); }
        await attachment.DisposeAsync();
    }

    public async Task DetachClientAsync(string clientId)
    {
        List<ClientAttachment> removed = [];
        await _registryGate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (RadioEntry entry in _radios.Values)
            {
                if (!entry.Attachments.Remove(clientId, out ClientAttachment? attachment)) continue;
                if (StringComparer.Ordinal.Equals(entry.OperatorClientId, clientId)) entry.OperatorClientId = null;
                removed.Add(attachment);
            }
        }
        finally { _registryGate.Release(); }
        foreach (ClientAttachment attachment in removed) await attachment.DisposeAsync().ConfigureAwait(false);
    }

    public async Task CloseRadioAsync(string radioId, string clientId)
    {
        RadioEntry entry;
        await _registryGate.WaitAsync();
        try
        {
            entry = FindRadio(radioId);
            if (entry.StationManaged)
                throw new UnauthorizedAccessException("The locked station radio is owned by the service and cannot be closed by a browser.");
            if (!StringComparer.Ordinal.Equals(entry.OwnerClientId, clientId))
                throw new UnauthorizedAccessException("Only the page that opened this physical radio may close it.");
            _radios.Remove(entry.RadioId);
            _radioIdsByEndpoint.Remove(entry.EndpointKey);
        }
        finally { _registryGate.Release(); }
        await entry.DisposeAsync();
    }

    private static async Task<ManagedRadio> OpenRadioAsync(
        RadioModelRegistration registration, RadioTransportKind transportKind, ConnectRequest request,
        CancellationToken cancellationToken)
    {
        if (transportKind != RadioTransportKind.Simulator && !registration.Model.SupportedTransports.Contains(transportKind))
            throw new ArgumentException($"{registration.Model.Model} does not advertise {transportKind} transport support.");
        Dictionary<string, string> settings = request.Settings is null
            ? new(StringComparer.OrdinalIgnoreCase)
            : new(request.Settings, StringComparer.OrdinalIgnoreCase);
        ResolvedConnectionSettings resolved = ConnectionSettingsResolver.Resolve(registration.Model, settings);
        var managedOptions = new ManagedRadioOptions
        {
            ModeApplicabilityPolicy = Enum.Parse<ModeApplicabilityPolicy>(request.ModeRestrictions, true)
        };
        if (transportKind == RadioTransportKind.Simulator)
        {
            if (!registration.Model.Id.Equals(Ftdx10CatProfile.ModelId, StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("This POC currently provides a simulator only for the FTDX10 model.");
            return await ManagedRadio.CreateAsync("web-radio", new SimulatedFtdx10Driver(), managedOptions,
                cancellationToken: cancellationToken);
        }

        RadioConnectionOptions options = new("web-radio", registration.Model.Id, settings) { ResolvedSettings = resolved };
        Func<IRadioTransport> transportFactory = transportKind switch
        {
            RadioTransportKind.Serial => CreateSerialTransport(registration.Model, request),
            RadioTransportKind.Tcp => CreateTcpTransport(request),
            _ => throw new NotSupportedException($"Transport {transportKind} is not supported by this POC.")
        };
        RadioDriverConnector connector = ct => registration.Factory.OpenAsync(options, transportFactory(), ct);
        return await ManagedRadio.CreateReconnectableAsync("web-radio", connector, managedOptions,
            cancellationToken: cancellationToken);
    }

    private static string GetEndpointKey(RadioModelDescriptor model, RadioTransportKind kind, ConnectRequest request) => kind switch
    {
        RadioTransportKind.Serial when !string.IsNullOrWhiteSpace(request.SerialPort) =>
            $"serial:{request.SerialPort.Trim().ToUpperInvariant()}",
        RadioTransportKind.Tcp when !string.IsNullOrWhiteSpace(request.TcpHost) && request.TcpPort is > 0 and <= 65535 =>
            $"tcp:{NormalizeHost(request.TcpHost)}:{request.TcpPort}",
        RadioTransportKind.Simulator => $"simulator:{model.Id.ToLowerInvariant()}",
        RadioTransportKind.Serial => throw new ArgumentException("Select or enter a serial port."),
        RadioTransportKind.Tcp => throw new ArgumentException("Enter a valid raw TCP host and port."),
        _ => throw new NotSupportedException($"Transport {kind} is not supported by this POC.")
    };

    private static string NormalizeHost(string host)
    {
        string value = host.Trim().ToLowerInvariant();
        if (value is "localhost") return IPAddress.Loopback.ToString();
        return IPAddress.TryParse(value, out IPAddress? address) ? address.ToString() : value;
    }

    private static string EndpointDisplay(RadioTransportKind kind, ConnectRequest request) => kind switch
    {
        RadioTransportKind.Serial => request.SerialPort!.Trim(),
        RadioTransportKind.Tcp => $"{request.TcpHost!.Trim()}:{request.TcpPort}",
        RadioTransportKind.Simulator => "In-process simulator",
        _ => kind.ToString()
    };

    private static Func<IRadioTransport> CreateSerialTransport(RadioModelDescriptor model, ConnectRequest request)
    {
        int baud = request.BaudRate ?? model.DefaultBaudRate ?? throw new ArgumentException("Select a baud rate.");
        SerialConnectionSettings serial = SerialConnectionSettings.FromModel(model, request.SerialPort!.Trim(), baud);
        return () => SerialRadioTransportFactory.Create(model, serial);
    }

    private static Func<IRadioTransport> CreateTcpTransport(ConnectRequest request)
    {
        var options = new TcpRadioTransportOptions { Host = request.TcpHost!.Trim(), Port = request.TcpPort!.Value };
        return () => new TcpRadioTransport(options);
    }

    private RadioEntry FindRadio(string radioId) => _radios.TryGetValue(radioId, out RadioEntry? entry)
        ? entry : throw new KeyNotFoundException($"Radio '{radioId}' is not active.");

    private ClientAttachment GetAttachment(string radioId, string clientId)
    {
        _registryGate.Wait();
        try
        {
            RadioEntry entry = FindRadio(radioId);
            return entry.Attachments.TryGetValue(clientId, out ClientAttachment? attachment)
                ? attachment
                : throw new UnauthorizedAccessException("This browser is not attached to that radio.");
        }
        finally { _registryGate.Release(); }
    }

    private static object ProjectRadio(RadioEntry entry) => new
    {
        entry.RadioId, entry.ModelId, entry.Manufacturer, entry.Model, transport = entry.TransportKind,
        endpoint = entry.EndpointDisplay, attachmentCount = entry.Attachments.Count
    };

    private IRadioSession Session(string radioId, string clientId) => GetAttachment(radioId, clientId).Session;
    public ValueTask<RadioSnapshot> GetSnapshotForClientAsync(string clientId, CancellationToken ct)
    {
        _registryGate.Wait(ct);
        try
        {
            foreach (RadioEntry entry in _radios.Values)
                if (entry.Attachments.TryGetValue(clientId, out ClientAttachment? attachment))
                    return attachment.Session.GetSnapshotAsync(ct);
            throw new UnauthorizedAccessException("This browser is not attached to the station radio.");
        }
        finally { _registryGate.Release(); }
    }

    public bool IsBrowserPttActive(string clientId)
    {
        _registryGate.Wait();
        try
        {
            return _radios.Values.Any(entry => entry.Attachments.TryGetValue(clientId, out ClientAttachment? attachment) &&
                attachment.TransmitLease is { } lease && lease.ExpiresAt > DateTimeOffset.UtcNow);
        }
        finally { _registryGate.Release(); }
    }
    public ValueTask<RadioSnapshot> GetSnapshotAsync(string radioId, string clientId, CancellationToken ct) => Session(radioId, clientId).GetSnapshotAsync(ct);
    public async Task<RadioSnapshot> RefreshAsync(string radioId, string clientId, CancellationToken ct) { IRadioSession session = Session(radioId, clientId); await session.RefreshStateAsync(ct); return await session.GetSnapshotAsync(ct); }
    public ValueTask SetFrequencyAsync(string radioId, string clientId, VfoId vfo, long value, CancellationToken ct)
    {
        EnsureRemoteFrequencyAllowed(value);
        return Session(radioId, clientId).SetFrequencyAsync(vfo, value, ct);
    }
    public ValueTask SetActiveVfoAsync(string radioId, string clientId, VfoId vfo, CancellationToken ct) => Session(radioId, clientId).SetActiveVfoAsync(vfo, ct);
    public ValueTask SetModeAsync(string radioId, string clientId, RadioMode mode, CancellationToken ct) => Session(radioId, clientId).SetModeAsync(mode, ct);
    public ValueTask SetSplitAsync(string radioId, string clientId, bool value, CancellationToken ct) => Session(radioId, clientId).SetSplitAsync(value, ct);
    public ValueTask<RadioControlValue> ReadControlAsync(string radioId, string clientId, RadioControlId id, CancellationToken ct) => Session(radioId, clientId).ReadControlAsync(id, ct);
    public ValueTask WriteControlAsync(string radioId, string clientId, RadioControlId id, int value, CancellationToken ct) => Session(radioId, clientId).WriteControlAsync(id, value, ct);
    public ValueTask<RadioSwitchValue> ReadSwitchAsync(string radioId, string clientId, RadioSwitchId id, CancellationToken ct) => Session(radioId, clientId).ReadSwitchAsync(id, ct);
    public ValueTask WriteSwitchAsync(string radioId, string clientId, RadioSwitchId id, bool value, CancellationToken ct) => Session(radioId, clientId).WriteSwitchAsync(id, value, ct);
    public ValueTask<RadioChoiceValue> ReadChoiceAsync(string radioId, string clientId, RadioChoiceId id, CancellationToken ct) => Session(radioId, clientId).ReadChoiceAsync(id, ct);
    public ValueTask WriteChoiceAsync(string radioId, string clientId, RadioChoiceId id, string value, CancellationToken ct) => Session(radioId, clientId).WriteChoiceAsync(id, value, ct);
    public ValueTask ExecuteActionAsync(string radioId, string clientId, RadioActionId id, CancellationToken ct) => Session(radioId, clientId).ExecuteActionAsync(id, ct);
    public ValueTask<RadioMeterReading> ReadMeterAsync(string radioId, string clientId, RadioMeterId id, CancellationToken ct) => Session(radioId, clientId).ReadMeterAsync(id, ct);
    public ValueTask<RadioPassbandValue> ReadPassbandAsync(string radioId, string clientId, CancellationToken ct) => Session(radioId, clientId).ReadPassbandAsync(ct);
    public ValueTask WritePassbandAsync(string radioId, string clientId, int value, CancellationToken ct) => Session(radioId, clientId).SetPassbandAsync(value, ct);

    public async ValueTask<RadioSnapshot> SetPttAsync(
        string radioId, string clientId, bool enabled, CancellationToken cancellationToken)
    {
        ClientAttachment attachment = GetAttachment(radioId, clientId);
        EnsurePttAuthorized(attachment);
        if (enabled)
        {
            RadioSnapshot current = await attachment.Session.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            EnsureRemotePttAllowed(current);
        }
        await attachment.PttGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (enabled)
            {
                LeaseToken lease = attachment.TransmitLease is { } current && current.ExpiresAt > DateTimeOffset.UtcNow
                    ? await attachment.Session.RenewLeaseAsync(current, WebTransmitLeaseDuration, cancellationToken).ConfigureAwait(false)
                    : await attachment.Session.AcquireLeaseAsync(LeaseKinds.Transmit, WebTransmitLeaseDuration, cancellationToken).ConfigureAwait(false);
                try
                {
                    await attachment.Session.SetPttAsync(true, lease, cancellationToken).ConfigureAwait(false);
                    attachment.TransmitLease = lease;
                }
                catch
                {
                    try { await attachment.Session.ReleaseLeaseAsync(lease, CancellationToken.None).ConfigureAwait(false); }
                    catch (InvalidLeaseException) { }
                    attachment.TransmitLease = null;
                    throw;
                }
            }
            else
            {
                await StopPttCoreAsync(attachment, cancellationToken).ConfigureAwait(false);
            }

            return await attachment.Session.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            attachment.PttGate.Release();
        }
    }

    public async ValueTask<PttLeaseStatus> RenewPttAsync(
        string radioId, string clientId, CancellationToken cancellationToken)
    {
        ClientAttachment attachment = GetAttachment(radioId, clientId);
        EnsurePttAuthorized(attachment);
        await attachment.PttGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RadioSnapshot snapshot = await attachment.Session.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (RemotePttViolation(snapshot) is string violation)
            {
                await StopPttCoreAsync(attachment, cancellationToken).ConfigureAwait(false);
                throw new UnauthorizedAccessException(violation);
            }
            LeaseToken current = attachment.TransmitLease
                ?? throw new InvalidOperationException("PTT is not active for this browser.");
            LeaseToken renewed = await attachment.Session.RenewLeaseAsync(
                current, WebTransmitLeaseDuration, cancellationToken).ConfigureAwait(false);
            attachment.TransmitLease = renewed;
            return new PttLeaseStatus(renewed.ExpiresAt);
        }
        catch (InvalidLeaseException)
        {
            attachment.TransmitLease = null;
            throw;
        }
        finally
        {
            attachment.PttGate.Release();
        }
    }

    private void EnsurePttAuthorized(ClientAttachment attachment)
    {
        if (_station.IsLocked && !_station.Access.AllowPtt)
            throw new UnauthorizedAccessException("PTT is disabled by station policy.");
        if (!attachment.IsOwner || attachment.Role != ClientRole.Operator)
            throw new UnauthorizedAccessException("Only the owning Operator page may control PTT.");
    }

    private void EnsureRemoteFrequencyAllowed(long frequencyHz)
    {
        if (!_station.IsLocked || _station.RemoteFrequencyPolicy.AllowedRanges.Count == 0) return;
        if (_station.RemoteFrequencyPolicy.AllowedRanges.Any(range =>
                frequencyHz >= range.MinimumHz && frequencyHz <= range.MaximumHz)) return;
        throw new ArgumentOutOfRangeException(nameof(frequencyHz), frequencyHz,
            "Frequency is outside the ranges assigned to this remote station.");
    }

    private void EnsureRemotePttAllowed(RadioSnapshot snapshot)
    {
        if (RemotePttViolation(snapshot) is string violation)
            throw new UnauthorizedAccessException(violation);
    }

    private string? RemotePttViolation(RadioSnapshot snapshot)
    {
        if (!_station.IsLocked || _station.RemoteFrequencyPolicy.AllowedRanges.Count == 0) return null;
        foreach (VfoId vfo in snapshot.Capabilities.Vfos.Available.Where(vfo => vfo != VfoId.Memory))
        {
            long? frequency = snapshot.State.FrequenciesHz.TryGetValue(vfo, out long value)
                ? value
                : snapshot.State.Vfos.TryGetValue(vfo, out RadioVfoState? state) ? state.FrequencyHz : null;
            if (frequency is null || !_station.RemoteFrequencyPolicy.AllowedRanges.Any(range =>
                    frequency.Value >= range.MinimumHz && frequency.Value <= range.MaximumHz))
                return $"PTT is unavailable because VFO {vfo} is outside the assigned remote frequency range.";
        }
        return null;
    }

    private static async ValueTask StopPttCoreAsync(
        ClientAttachment attachment, CancellationToken cancellationToken)
    {
        LeaseToken lease = attachment.TransmitLease is { } current && current.ExpiresAt > DateTimeOffset.UtcNow
            ? current
            : await attachment.Session.AcquireLeaseAsync(
                LeaseKinds.Transmit, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        try
        {
            await attachment.Session.SetPttAsync(false, lease, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try { await attachment.Session.ReleaseLeaseAsync(lease, CancellationToken.None).ConfigureAwait(false); }
            catch (InvalidLeaseException) { }
            attachment.TransmitLease = null;
        }
    }

    public async Task StreamSnapshotsAsync(string radioId, string clientId, WebSocket socket, CancellationToken cancellationToken)
    {
        ClientAttachment attachment = GetAttachment(radioId, clientId);
        long generation = Interlocked.Increment(ref attachment.EventStreamGeneration);
        try
        {
            RadioSnapshot initial = await attachment.Session.GetSnapshotAsync(cancellationToken);
            initial = await EnforceRemotePttPolicyAsync(attachment, initial, cancellationToken).ConfigureAwait(false);
            await SendAsync(socket, new { type = "snapshot", snapshot = initial }, cancellationToken);
            await foreach (var radioEvent in attachment.Session.WatchEventsAsync(cancellationToken))
            {
                if (socket.State != WebSocketState.Open) break;
                RadioSnapshot snapshot = await attachment.Session.GetSnapshotAsync(cancellationToken);
                snapshot = await EnforceRemotePttPolicyAsync(attachment, snapshot, cancellationToken).ConfigureAwait(false);
                await SendAsync(socket, new { type = "radioEvent", radioEvent.Sequence, radioEvent.Kind, radioEvent.OccurredAt, snapshot }, cancellationToken);
            }
        }
        finally
        {
            await ForceReceiveAfterEventDisconnectAsync(attachment).ConfigureAwait(false);
            _ = ReleaseDisconnectedAttachmentAsync(radioId, clientId, attachment, generation);
        }
    }

    private async ValueTask<RadioSnapshot> EnforceRemotePttPolicyAsync(
        ClientAttachment attachment, RadioSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (attachment.TransmitLease is null || RemotePttViolation(snapshot) is null) return snapshot;
        await attachment.PttGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (attachment.TransmitLease is not null)
                await StopPttCoreAsync(attachment, cancellationToken).ConfigureAwait(false);
        }
        finally { attachment.PttGate.Release(); }
        return await attachment.Session.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ForceReceiveAfterEventDisconnectAsync(ClientAttachment attachment)
    {
        if (attachment.TransmitLease is null) return;
        await attachment.PttGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (attachment.TransmitLease is not null)
                await StopPttCoreAsync(attachment, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidLeaseException or ObjectDisposedException) { }
        finally { attachment.PttGate.Release(); }
    }

    private async Task ReleaseDisconnectedAttachmentAsync(
        string radioId, string clientId, ClientAttachment attachment, long generation)
    {
        await Task.Delay(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        ClientAttachment? removed = null;
        await _registryGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_radios.TryGetValue(radioId, out RadioEntry? entry) ||
                !entry.Attachments.TryGetValue(clientId, out ClientAttachment? current) ||
                !ReferenceEquals(current, attachment) ||
                Volatile.Read(ref attachment.EventStreamGeneration) != generation) return;
            entry.Attachments.Remove(clientId);
            if (StringComparer.Ordinal.Equals(entry.OperatorClientId, clientId)) entry.OperatorClientId = null;
            removed = attachment;
        }
        finally { _registryGate.Release(); }
        if (removed is not null) await removed.DisposeAsync().ConfigureAwait(false);
    }

    private Task SendAsync(WebSocket socket, object value, CancellationToken ct) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value, _json), WebSocketMessageType.Text, true, ct);

    public async ValueTask DisposeAsync()
    {
        RadioEntry[] entries;
        await _registryGate.WaitAsync();
        try { entries = _radios.Values.ToArray(); _radios.Clear(); _radioIdsByEndpoint.Clear(); }
        finally { _registryGate.Release(); }
        foreach (RadioEntry entry in entries) await entry.DisposeAsync();
        _registryGate.Dispose();
    }

    private sealed class ClientAttachment(
        string clientId, IRadioSession session, bool isOwner, ClientRole role) : IAsyncDisposable
    {
        public string ClientId { get; } = clientId;
        public IRadioSession Session { get; } = session;
        public bool IsOwner { get; } = isOwner;
        public ClientRole Role { get; } = role;
        public SemaphoreSlim PttGate { get; } = new(1, 1);
        public LeaseToken? TransmitLease { get; set; }
        public long EventStreamGeneration;

        public async ValueTask DisposeAsync()
        {
            var failures = new List<Exception>();
            await PttGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (TransmitLease is { } lease && lease.ExpiresAt > DateTimeOffset.UtcNow)
                {
                    try { await Session.SetPttAsync(false, lease, CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception exception) when (exception is InvalidLeaseException or ObjectDisposedException) { }
                    catch (Exception exception) { failures.Add(exception); }
                    try { await Session.ReleaseLeaseAsync(lease, CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception exception) when (exception is InvalidLeaseException or ObjectDisposedException) { }
                    catch (Exception exception) { failures.Add(exception); }
                }
                TransmitLease = null;
                try { await Session.DisposeAsync().ConfigureAwait(false); }
                catch (Exception exception) { failures.Add(exception); }
            }
            finally
            {
                PttGate.Release();
                PttGate.Dispose();
            }

            if (failures.Count == 1)
                ExceptionDispatchInfo.Capture(failures[0]).Throw();
            if (failures.Count > 1)
                throw new AggregateException("Web attachment cleanup encountered multiple failures.", failures);
        }
    }

    private sealed class RadioEntry(
        string radioId, string endpointKey, string endpointDisplay, string modelId, string manufacturer,
        string model, RadioTransportKind transportKind, ManagedRadio radio, string ownerClientId, bool ownerCanWrite,
        bool stationManaged)
        : IAsyncDisposable
    {
        public string RadioId { get; } = radioId;
        public string EndpointKey { get; } = endpointKey;
        public string EndpointDisplay { get; } = endpointDisplay;
        public string ModelId { get; } = modelId;
        public string Manufacturer { get; } = manufacturer;
        public string Model { get; } = model;
        public RadioTransportKind TransportKind { get; } = transportKind;
        public ManagedRadio Radio { get; } = radio;
        public string OwnerClientId { get; } = ownerClientId;
        public bool OwnerCanWrite { get; } = ownerCanWrite;
        public bool StationManaged { get; } = stationManaged;
        public string? OperatorClientId { get; set; }
        public Dictionary<string, ClientAttachment> Attachments { get; } = new(StringComparer.Ordinal);

        public async ValueTask DisposeAsync()
        {
            foreach (ClientAttachment attachment in Attachments.Values) await attachment.DisposeAsync();
            Attachments.Clear();
            await Radio.DisposeAsync();
        }
    }
}
