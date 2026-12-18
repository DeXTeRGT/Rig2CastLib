namespace Rig2Cast.SoftwareWinKey;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            KeyerOptions options = KeyerOptions.Parse(args);
            using var shutdown = new CancellationTokenSource();
            Console.CancelKeyPress += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                shutdown.Cancel();
            };

            void Log(string message) => Console.WriteLine($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} {message}");
            using IKeyOutput physicalOutput = options.Output switch
            {
                OutputKind.Diagnostic => new DiagnosticKeyOutput(Log),
                OutputKind.Serial => new SerialKeyOutput(options.SerialPort!, options.ControlLine, options.KeyDownAsserted),
                OutputKind.Rfc2217 => new PersistentRfc2217KeyOutput(options.Rfc2217Host!, options.Rfc2217Port!.Value,
                    options.ControlLine, options.KeyDownAsserted, Log),
                _ => throw new InvalidOperationException($"Unsupported output type {options.Output}.")
            };
            IKeyOutput CreateOutput() => new SessionKeyOutput(physicalOutput);

            Log($"Output: {DescribeOutput(options)}; initial speed: {options.DefaultWpm} WPM.");
            Log("Press Ctrl+C to stop.");
            using var server = new WinKeyServer(options, CreateOutput, Log);
            await server.RunAsync(shutdown.Token).ConfigureAwait(false);
            return 0;
        }
        catch (HelpRequestedException)
        {
            Console.WriteLine(KeyerOptions.Help);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Error: {error.Message}");
            Console.Error.WriteLine("Use --help for usage.");
            return 2;
        }
    }

    private static string DescribeOutput(KeyerOptions options) => options.Output switch
    {
        OutputKind.Diagnostic => "diagnostic",
        OutputKind.Serial => $"serial {options.SerialPort}, {options.ControlLine.ToString().ToUpperInvariant()}, key-down " +
            (options.KeyDownAsserted ? "asserted" : "deasserted"),
        OutputKind.Rfc2217 => $"RFC 2217 {options.Rfc2217Host}:{options.Rfc2217Port}, " +
            $"{options.ControlLine.ToString().ToUpperInvariant()}, key-down " +
            (options.KeyDownAsserted ? "asserted" : "deasserted"),
        _ => options.Output.ToString()
    };
}
