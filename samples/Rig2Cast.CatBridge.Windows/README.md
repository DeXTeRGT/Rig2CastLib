# Rig2Cast Windows CAT Bridge

This tray application exposes an authenticated Rig2Cast WebGui CAT bridge as a raw loopback TCP endpoint for logging software such as DXLog.

## Build and install

```powershell
dotnet publish .\Rig2Cast.CatBridge.Windows.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
.\bin\Release\net8.0-windows\win-x64\publish\Rig2Cast.CatBridge.Windows.exe --install
```

The install command registers the `rig2cast-cat://` browser protocol for the current Windows user; it does not require administrator rights. Use `--uninstall` to remove that registration.

## Use

1. Enable `Radio.AllowWssCat` in the WebGui station configuration.
2. Grant the WebGui user the `cat.bridge` permission.
3. Sign in and select **Start DXLog CAT**.
4. Allow the browser to open Rig2Cast CAT Bridge.
5. Configure DXLog for raw TCP at `127.0.0.1`, port `4533` by default.

Double-click the tray icon or select **Settings...** to change the local TCP port. Settings are stored per user under `%LOCALAPPDATA%\Rig2Cast\CatBridge\settings.json`; a port change applies on the next launch.

The bridge accepts one DXLog client. It binds only to IPv4 loopback and forwards CAT bytes without parsing or filtering them. Closing the authorizing WebGui page ends its lease and disconnects the bridge cleanly.
