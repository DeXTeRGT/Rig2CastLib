# Rig2Cast Windows Station Bridge

This tray application exposes the CAT and Winkeyer services authorized by Rig2Cast WebGui as independent raw loopback TCP endpoints for logging software.

## Build and registration

```powershell
dotnet publish .\Rig2Cast.CatBridge.Windows.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
.\bin\Release\net10.0-windows\win-x64\publish\Rig2Cast.StationBridge.Windows.exe --install
```

The install command registers `rig2cast-bridge://` for the current Windows user. Use `--uninstall` to remove it.

The bridge is framework-dependent. Install the **Microsoft .NET 10 Desktop Runtime (x64)** on each client computer. The ASP.NET Core Runtime, ordinary .NET Runtime, SDK, and x86 Desktop Runtime are not the intended prerequisites.

## Use

1. Enable `Radio.AllowWssCat` and/or one TCP keyer's `AllowWssBridge` in the station configuration.
2. Grant the operator `cat.bridge` and/or the resource-specific `keyer.bridge` permission.
3. Own and connect the WebGui station session, then select **Start Station Bridge**.
4. Configure the logger for CAT at `127.0.0.1:4533` and Winkeyer at `127.0.0.1:4534` by default.

The settings dialog changes both local ports. Each listener accepts one logger at a time and remains available after the logger disconnects or crashes. CAT and keyer upstream failures are isolated. Closing the authorizing WebGui page ends the lease and both bridges. Settings are stored under `%LOCALAPPDATA%\Rig2Cast\StationBridge\settings.json`.
