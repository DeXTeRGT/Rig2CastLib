# Rig2Cast Web GUI POC

This independent sample hosts multiple Rig2Cast radios behind an ASP.NET Core REST/WebSocket boundary and serves a capability-driven browser UI from the same process. The UI contains no radio-model-specific control lists: model connection fields come from `RadioModelDescriptor`, while operational controls come from the connected driver's `RadioCapabilities`.

The server owns physical connections. A canonical serial port or raw TCP endpoint can be opened only once. The first browser opens and owns the radio; another browser requesting the same endpoint is attached to that existing `ManagedRadio` with a separate read-only observer session. Different endpoints create independent managed radios and may operate simultaneously.

The optional Windows Station Bridge exposes authorized CAT and Winkeyer services as raw loopback TCP endpoints. Enable CAT with `Radio.AllowWssCat` and `cat.bridge`; enable the configured TCP keyer with `Keyers[].AllowWssBridge` and the resource-aware `keyer.bridge` permission. A bridged keyer is exclusive and is shown as **Reserved for Station Bridge** instead of being opened by the built-in WebGui keyer client. **Start Station Bridge** creates a single-use 30-second ticket and a page-renewed 15-second lease. One multiplexed WSS connection carries independent CAT and keyer streams; the Windows listeners default to `127.0.0.1:4533` and `127.0.0.1:4534`, accept one logger connection per service, and remain available for reconnects until the browser lease ends.

## FTDX10 spectrum

Locked-station configuration can enable the FTDX10 SPI-adapter spectrum receiver. The source may be the adapter itself or an FTDX10 Spectrum UDP relay because both use the same three-fragment protocol. The browser displays the 790-bin live spectrum and the VFO A/B frequencies and modes embedded in that stream. Clicking the plot tunes the stream's active VFO through Rig2Cast; dragging either marker tunes that VFO. Normal operator authorization, driver capabilities, and `RemoteFrequencyPolicy` restrictions still apply.

```json
"Spectrum": {
  "Enabled": true,
  "SourceHost": "192.168.0.29",
  "UdpPort": 51235,
  "HelloIntervalSeconds": 2,
  "MaximumFramesPerSecond": 30,
  "Average": 4,
  "MinimumLevel": 70,
  "MaximumLevel": 150,
  "ShowWaterfall": true,
  "WaterfallHeight": 260,
  "WaterfallRate": 15
}
```

The WebGui sends `HELLO` to the configured UDP endpoint and filters incoming datagrams by source address. If the configured UDP port is already occupied locally, it automatically binds an ephemeral receive port. `Average` sets the initial browser averaging depth and must be from 1 through 10; it can also be changed live in the spectrum header. `MinimumLevel` and `MaximumLevel` control the display range using the same clamped normalization as the reference viewer and must be within 0–255, with maximum greater than minimum. `ShowWaterfall` defines its initial visibility, `WaterfallHeight` accepts 100–800 pixels, and `WaterfallRate` accepts 1–60 new rows per second. The display uses the Turbo palette. `GET /api/v1/spectrum/status` reports receiver and frame counters.

## TCP relay switches

`RelaySwitches` configures one or more persistent TCP connections to compatible station switch modules. Each displayed button can be a latched ON/OFF output, a momentary pulse, or a relay macro, with an independent caption and optional confirmation. Macro buttons use `"Mode": "Macro"` and `MacroNumber` from 1 through 10 and send `MACRO n`. `ShowAllOff` enables the module-wide ALL OFF action. See `relay-switches.example.fragment.json` for a complete example.

Relay state remains visible to users granted `relay-switch.view`. Commands require active radio ownership plus `relay-switch.control`; ALL OFF additionally requires `relay-switch.all-off`. Relay writes are inhibited while that browser owns an active PTT lease. The server polls `STATUS`, presents confirmed hardware state separately from desired state, reconnects after transport failures, and never automatically retries a state-changing command. Interlock, inhibit, and module rejection responses remain visible on the affected switch card. Commands are busy per module rather than globally, so operating a relay does not freeze unrelated WebGui controls.

## Run

```powershell
dotnet run --project samples/Rig2Cast.WebGui
```

Open `http://127.0.0.1:8080`. To listen on a VPN/LAN interface, explicitly set the ASP.NET Core URL, for example:

```powershell
dotnet run --project samples/Rig2Cast.WebGui -- --urls http://0.0.0.0:8080
```

## Install as a Linux service under `/opt`

The deployment below is self-contained, so the target does not need a separate
.NET runtime. It must be published for the target Linux architecture. Use
`linux-x64` on an Intel/AMD host or `linux-arm64` on a 64-bit ARM host such as a
recent Raspberry Pi.

Publish on the Linux target (or publish elsewhere and copy the resulting directory):

```bash
dotnet publish samples/Rig2Cast.WebGui/Rig2Cast.WebGui.csproj \
  --configuration Release \
  --runtime linux-x64 \
  --self-contained true \
  --output /tmp/rig2cast-webgui-publish
```

Then install it. Run these commands from the repository root:

```bash
sudo useradd --system --user-group --home-dir /nonexistent \
  --shell /usr/sbin/nologin rig2cast
sudo usermod --append --groups dialout rig2cast

sudo install -d -o root -g root -m 0755 /opt/rig2cast-webgui
sudo cp -a /tmp/rig2cast-webgui-publish/. /opt/rig2cast-webgui/
sudo chown -R root:root /opt/rig2cast-webgui
sudo chmod -R a-w /opt/rig2cast-webgui
sudo chmod 0755 /opt/rig2cast-webgui/Rig2Cast.WebGui

sudo install -o root -g root -m 0644 \
  samples/Rig2Cast.WebGui/deploy/linux/rig2cast-webgui.service \
  /etc/systemd/system/rig2cast-webgui.service
sudo install -o root -g root -m 0640 \
  samples/Rig2Cast.WebGui/deploy/linux/rig2cast-webgui.env.example \
  /etc/rig2cast-webgui.env

sudo systemctl daemon-reload
sudo systemctl enable --now rig2cast-webgui
```

Edit `/etc/rig2cast-webgui.env` before exposing the service. The default listens
only on `127.0.0.1:8080`. Set `URLS=http://0.0.0.0:8080` for access on a trusted
LAN/VPN, and set `Rig2Cast__AllowWrites=true` only when radio control and PTT are
intended. This sample has no authentication or TLS and should not be exposed
directly to the Internet.

Useful service commands:

```bash
systemctl status rig2cast-webgui
journalctl -u rig2cast-webgui -f
sudo systemctl restart rig2cast-webgui
curl http://127.0.0.1:8080/api/v1/status
```

Serial radios normally appear as `/dev/ttyUSB*` or `/dev/ttyACM*`. The service user
is placed in the conventional `dialout` group for access. On distributions using a
different device-owning group, replace `dialout` in both the `usermod` command and
the unit's `SupplementaryGroups` line. If a device still cannot be opened, inspect
its ownership with `ls -l /dev/ttyUSB0` (using the actual device name) and restart
the service after correcting the group or an applicable udev rule.

To deploy an update, stop the service, replace the contents of
`/opt/rig2cast-webgui` with a new publish output, restore the ownership and
read-only permissions shown above, and start it again. Preserve
`/etc/rig2cast-webgui.env`; configuration intentionally lives outside `/opt`.

The server is read-only by default. Radio writes, including PTT, require both server permission and the connection-page checkbox:

```powershell
$env:Rig2Cast__AllowWrites='true'
dotnet run --project samples/Rig2Cast.WebGui
```

PTT is available only to the owning Operator page when the radio advertises writable transmit support. It uses a 10-second transmit lease that the controlling browser renews every five seconds; loss of the page or connection stops renewal and lets the runtime force RX. Arbitrary raw CAT is deliberately not exposed. This POC uses plain HTTP and has no authentication; expose it only on a trusted host/network or through a VPN. TLS and authentication belong before Internet exposure.

## API outline

- `GET /api/v1/models` and `/serial-ports`: capability-independent discovery.
- `GET /api/v1/radios`: active server-owned radio connections.
- `POST /api/v1/radios/connect`: open a new endpoint or attach to the existing radio using it.
- `POST /api/v1/radios/{radioId}/detach`: remove only the calling browser's observer session.
- `DELETE /api/v1/radios/{radioId}`: explicitly close a physical radio; only its opening browser may do this.
- `GET /api/v1/radios/{radioId}/snapshot` and `POST /refresh`: capability/state projection.
- Generic frequency, mode, split, numeric, switch, choice and meter routes are scoped by `radioId` and keyed by advertised identifiers.
- `PUT /api/v1/radios/{radioId}/ptt` toggles lease-protected PTT and `POST /ptt/renew` renews an active browser-owned transmit lease.
- WebSocket `/api/v1/radios/{radioId}/events?clientId=...` sends an initial snapshot and updated snapshots for that radio.

The main tuning dial and promoted gain controls follow circular finger/pointer motion like physical knobs. Mouse-wheel and keyboard-arrow operation remain available, using the advertised tuning/control step; Shift provides 10x and Ctrl 100x acceleration on devices with keyboards. Split transmit VFO cards use a red border while the active receive VFO remains cyan.

VFO writes use a per-VFO coalescing pipeline rather than a stop-to-send debounce. The first value is sent immediately, continued movement sends at most eight writes per second with only one request in flight, intermediate pending values are replaced by the newest value, and the final value is always delivered. Incoming event snapshots cannot overwrite a newer optimistic frequency while a write is pending.

When the driver advertises a tuning-step choice, each visible VFO card provides a touch-friendly step selector and tuning gestures use that selected value. The front panel omits the rarely used Memory VFO card, promotes advertised AF/RF gain and squelch controls to rotary-style controls, and polls only the one-to-three meters selected under More. Signal strength, power, and SWR are preferred by default when available; transmit-only meters remain idle while receiving. Open radio and audio WebSockets are linked to host shutdown and are aborted when the application stops, so a connected browser cannot delay service termination.

The CONNECTION and PANELS buttons in the radio header independently hide the setup sidebar and the complete lower tab area for a compact radio-focused view. These browser-local preferences persist across reloads, and the header buttons remain available to restore either area.

These interactions were physically validated on an FTDX10 on 2026-09-06: wheel
tuning addressed the intended VFO with each modifier, the split transmit border
followed the TX VFO, PTT toggled normally, and loss of browser renewal returned the
radio to RX after the lease safety window.

Known deferred presentation gap: the passband field does not yet reliably retain its
read value across WebSocket redraws or derive its discrete/ranged limits from the
current mode's passband constraint. Driver/runtime passband support is present, and
the existing Filter Width and roofing-filter controls remain available until the
canonical passband presentation is completed.

REST operations on an attached radio require the browser's `X-Rig2Cast-Client` identity header. This identity separates sessions but is not authentication; the POC must remain on a trusted network or VPN.

Only the FTDX10 simulator is included in this first POC. All built-in models can connect over their advertised physical transports.

## Browser audio streaming

The Audio tab is a duplex client for a GhostLink/AUDIO_STREAMING_CS_LINUX server. The WebGui process bridges browser WebSocket PCM to the server's dual TCP streams and uses the same Concentus 2.2.2 Opus codec and wire format as that server. Configure the ports from the server's perspective: **TX port** carries radio audio to the browser and **RX port** receives browser microphone audio. Defaults are 6001 and 6002.

Audio is fixed at the server-compatible 48 kHz, mono, 20 ms format. Browser microphone access works on localhost or an HTTPS origin. This endpoint has no authentication and can open outbound TCP connections, so keep the WebGui on a trusted LAN/VPN and do not expose it directly to the Internet.

## Locked station mode

Set `Rig2Cast__StationConfig` to a server-side JSON file to turn the WebGui into a single-station appliance. See `deploy/linux/station.example.json`. The configured model, CAT endpoint, GhostLink host and ports are enforced by the server and are not accepted from the browser. The service owns and auto-opens the radio, while the first attached browser receives operator access and later browsers remain observers.

In locked mode Rig2Cast is GhostLink's single client while browser audio is active. With the default `OnDemand` policy, Start audio connects both GhostLink TCP directions and an explicit Stop releases both immediately so another native client can use GhostLink. An unexpected browser loss keeps a configurable reconnect grace window before release. Backend failures reconnect both directions together with exponential backoff only while browser audio is requested. A second browser identity is refused audio while the current audio lease is active, and queues are cleared across failures so stale speech is not replayed.

Example Linux deployment:

```bash
sudo install -d -o root -g rig2cast -m 0750 /etc/rig2cast
sudo install -o root -g rig2cast -m 0640 \
  samples/Rig2Cast.WebGui/deploy/linux/station.example.json \
  /etc/rig2cast/station.json
```

Then set these values in `/etc/rig2cast-webgui.env` and restart the service:

```ini
Rig2Cast__AllowWrites=true
Rig2Cast__StationConfig=/etc/rig2cast/station.json
```

### Remote frequency assignment

A locked station can restrict frequency changes requested by web clients to explicit ranges. Add `RemoteFrequencyPolicy` to `station.json`:

```json
"RemoteFrequencyPolicy": {
  "AllowedRanges": [
    {
      "Name": "20 metres",
      "MinimumHz": 14000000,
      "MaximumHz": 14350000
    }
  ]
}
```

The server rejects web frequency writes outside these inclusive limits, while physical front-panel tuning remains unrestricted and is still reflected in the browser. Web PTT is available only while every advertised non-Memory VFO is inside an allowed range; it becomes available again automatically when all VFOs return. If a physical frequency change violates the policy while a browser-owned PTT lease is active, Rig2Cast releases that lease. An absent or empty `AllowedRanges` list preserves unrestricted behavior.
