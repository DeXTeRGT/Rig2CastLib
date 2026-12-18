using System.Globalization;
using System.Net;

namespace Rig2Cast.SoftwareWinKey;

internal enum ControlLine { Dtr, Rts }
internal enum OutputKind { Serial, Rfc2217, Diagnostic }

internal sealed record KeyerOptions(
    IPAddress ListenAddress,
    int ListenPort,
    OutputKind Output,
    string? SerialPort,
    string? Rfc2217Host,
    int? Rfc2217Port,
    ControlLine ControlLine,
    bool KeyDownAsserted,
    int DefaultWpm)
{
    public static string Help => """
        Rig2Cast Software WinKey emulator

        Usage:
          Rig2Cast.SoftwareWinKey [options]

        Options:
          --listen <address:port>       TCP endpoint (default 0.0.0.0:8000)
          --output <serial|rfc2217|diagnostic>
                                        Key output type (default serial)
          --serial <port>               COM5, /dev/ttyUSB0, etc.
          --rfc2217 <host:port>         ser2net RFC 2217 endpoint
          --line <DTR|RTS>              Serial control line (default DTR)
          --key-down <asserted|deasserted>
                                        Control-line state for key down (default asserted)
          --wpm <5..99>                 Initial speed (default 25)
          --help                        Show this help

        Examples:
          Rig2Cast.SoftwareWinKey --serial COM5 --line DTR
          Rig2Cast.SoftwareWinKey --output rfc2217 --rfc2217 192.168.1.50:3001 --line RTS
          Rig2Cast.SoftwareWinKey --listen 0.0.0.0:8000 --serial /dev/ttyUSB0 --line RTS
          Rig2Cast.SoftwareWinKey --listen 127.0.0.1:8000 --output diagnostic
        """;

    public static KeyerOptions Parse(string[] args)
    {
        IPAddress address = IPAddress.Any;
        int port = 8000;
        OutputKind output = OutputKind.Serial;
        string? serialPort = null;
        string? rfc2217Host = null;
        int? rfc2217Port = null;
        ControlLine line = ControlLine.Dtr;
        bool asserted = true;
        int wpm = 25;

        for (int index = 0; index < args.Length; index++)
        {
            string option = args[index];
            string Value() => index + 1 < args.Length
                ? args[++index]
                : throw new ArgumentException($"Missing value after '{option}'.");
            switch (option.ToLowerInvariant())
            {
                case "--listen":
                    ParseEndpoint(Value(), out address, out port);
                    break;
                case "--output":
                    output = ParseChoice<OutputKind>(Value(), "output");
                    break;
                case "--serial":
                    serialPort = Value();
                    break;
                case "--rfc2217":
                    ParseHostEndpoint(Value(), out rfc2217Host, out int remotePort);
                    rfc2217Port = remotePort;
                    break;
                case "--line":
                    line = ParseChoice<ControlLine>(Value(), "control line");
                    break;
                case "--key-down":
                    asserted = Value().ToLowerInvariant() switch
                    {
                        "asserted" => true,
                        "deasserted" => false,
                        _ => throw new ArgumentException("--key-down must be 'asserted' or 'deasserted'.")
                    };
                    break;
                case "--wpm":
                    if (!int.TryParse(Value(), NumberStyles.None, CultureInfo.InvariantCulture, out wpm) || wpm is < 5 or > 99)
                        throw new ArgumentException("--wpm must be between 5 and 99.");
                    break;
                case "--help":
                case "-h":
                    throw new HelpRequestedException();
                default:
                    throw new ArgumentException($"Unknown option '{option}'. Use --help for usage.");
            }
        }

        if (output == OutputKind.Serial && string.IsNullOrWhiteSpace(serialPort))
            throw new ArgumentException("--serial is required when --output is serial.");
        if (output == OutputKind.Rfc2217 && (string.IsNullOrWhiteSpace(rfc2217Host) || rfc2217Port is null))
            throw new ArgumentException("--rfc2217 is required when --output is rfc2217.");
        return new(address, port, output, serialPort, rfc2217Host, rfc2217Port, line, asserted, wpm);
    }

    private static T ParseChoice<T>(string value, string name) where T : struct, Enum =>
        Enum.TryParse(value, true, out T parsed)
            ? parsed
            : throw new ArgumentException($"Unknown {name} '{value}'.");

    private static void ParseEndpoint(string value, out IPAddress address, out int port)
    {
        int separator = value.LastIndexOf(':');
        if (separator <= 0 || !IPAddress.TryParse(value[..separator].Trim('[', ']'), out address!) ||
            !int.TryParse(value[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port) ||
            port is < 1 or > 65535)
            throw new ArgumentException($"Invalid listen endpoint '{value}'. Expected address:port.");
    }

    private static void ParseHostEndpoint(string value, out string host, out int port)
    {
        int separator = value.LastIndexOf(':');
        host = separator > 0 ? value[..separator].Trim('[', ']') : string.Empty;
        if (string.IsNullOrWhiteSpace(host) ||
            !int.TryParse(value[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port) ||
            port is < 1 or > 65535)
            throw new ArgumentException($"Invalid RFC 2217 endpoint '{value}'. Expected host:port.");
    }
}

internal sealed class HelpRequestedException : Exception;
