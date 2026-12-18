# Rig2Cast Software WinKey

Proof-of-concept K1EL WinKey 2.x compatible TCP server that generates CW through a local serial port's DTR or RTS control line. It runs on .NET 8 on Windows and Linux, including Raspberry Pi.

Only one WinKey TCP client is accepted at a time. Additional connections are rejected. The output is always returned to key-up when a client disconnects, an error occurs, Ctrl+C is pressed, or the process exits normally.

## Run

Windows:

```powershell
dotnet run --project Rig2Cast.SoftwareWinKey -- --listen 0.0.0.0:8000 --serial COM5 --line DTR --key-down asserted --wpm 25
```

Linux:

```bash
dotnet run --project Rig2Cast.SoftwareWinKey -- --listen 0.0.0.0:8000 --serial /dev/ttyUSB0 --line RTS --key-down asserted --wpm 25
```

Test without a radio or serial adapter:

```powershell
dotnet run --project Rig2Cast.SoftwareWinKey -- --listen 127.0.0.1:8000 --output diagnostic
```

RFC 2217 output through ser2net:

```bash
dotnet run --project Rig2Cast.SoftwareWinKey -- --listen 0.0.0.0:8000 --output rfc2217 --rfc2217 192.168.1.50:3001 --line DTR --key-down asserted
```

The corresponding modern ser2net YAML connection must use RFC 2217, not raw TCP:

```yaml
connection: &cw-key
  accepter: telnet(rfc2217),tcp,3001
  connector: serialdev,/dev/ttyUSB0,1200N81
```

Use `--help` for all options. The DXLog-facing listener carries raw WinKey protocol bytes; only the connection from this program to ser2net uses Telnet/RFC 2217.

## Connection recovery

The physical key output belongs to the application, not to an individual logger session. RFC 2217 connects when the application starts, initializes both DTR and RTS off, and remains connected while WinKey clients come and go. If unavailable, it retries every two seconds in the background.

If an established key-output connection fails during transmission, keying is aborted, the output is returned to key-up when possible, and only that WinKey client is disconnected. Interrupted CW is never resumed after reconnection. The TCP listener remains available for the logger to reconnect; the process does not terminate. Transient listener accept errors are also logged and retried.

## Hardware caution

Do not assume that an RS-232 voltage-level DTR or RTS output can be wired directly to a transceiver key input. Use a suitable transistor, optocoupler, or purpose-built keying interface for the radio and adapter involved.
