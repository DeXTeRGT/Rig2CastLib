namespace Rig2Cast.Keyers;

public sealed record CwKeyerCapabilities(
    int MinimumWpm,
    int MaximumWpm,
    bool SupportsProsigns,
    bool SupportsAbort,
    bool SupportsStatus,
    bool SupportsBufferedSpeed,
    int MaximumSafeMessageBytes);

public sealed record CwKeyerStatus(
    bool Busy,
    bool BufferAlmostFull,
    bool BreakIn,
    int? SpeedPotOffset,
    byte RawValue);

public abstract record CwToken;
public sealed record CwText(string Value) : CwToken;
public sealed record CwProsign(string Value) : CwToken;

public sealed record CwKeyerModelDescriptor(
    string Id,
    string Manufacturer,
    string Model,
    IReadOnlyList<string> SupportedTransports,
    int DefaultBaudRate);

public interface ICwKeyerTransport : IAsyncDisposable
{
    ValueTask OpenAsync(CancellationToken cancellationToken);
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken);
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken);
}

public interface ICwKeyer : IAsyncDisposable
{
    CwKeyerCapabilities Capabilities { get; }
    Version ProtocolVersion { get; }
    CwKeyerStatus Status { get; }
    Task Completion { get; }
    event EventHandler<CwKeyerStatus>? StatusChanged;

    ValueTask SetSpeedAsync(int wordsPerMinute, CancellationToken cancellationToken);
    ValueTask SendAsync(IEnumerable<CwToken> tokens, CancellationToken cancellationToken);
    ValueTask AbortAsync(CancellationToken cancellationToken);
    ValueTask RequestStatusAsync(CancellationToken cancellationToken);
}

public interface ICwKeyerDriverFactory
{
    CwKeyerModelDescriptor Model { get; }
    ValueTask<ICwKeyer> OpenAsync(
        ICwKeyerTransport transport,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken);
}

public sealed class CwKeyerDriverCatalog
{
    private readonly Dictionary<string, ICwKeyerDriverFactory> _factories = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<CwKeyerModelDescriptor> Models => _factories.Values.Select(factory => factory.Model).ToArray();
    public void Register(ICwKeyerDriverFactory factory) => _factories.Add(factory.Model.Id, factory);
    public ICwKeyerDriverFactory Find(string modelId) =>
        _factories.TryGetValue(modelId, out ICwKeyerDriverFactory? factory)
            ? factory
            : throw new KeyNotFoundException($"CW keyer model '{modelId}' is not registered.");
}
