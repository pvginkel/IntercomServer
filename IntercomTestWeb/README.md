# IntercomTestWeb

A web-based replacement for the WPF **IntercomTest** desktop tool. ASP.NET Core (net9.0) backend +
React/Vite SPA, single process, single origin. See `docs/INTERCOM_TEST_WEB.md` for the full
architecture and the phase plan.

**Phase A + B implemented — control plane, UI, and the live audio bridge.** Implemented:

- MQTT control client: discovers real devices on the bus, tracks their configuration/state.
- REST command API (§6.1) + the `/ws/events` JSON push channel (§6.2).
- Simulated-device MQTT presence: each sim device has its own MQTT identity, advertises a UDP
  endpoint, and responds to `set/*` (LED / recording / endpoints).
- **Live audio bridge (Phase B):** binary `/ws/audio/{simDeviceId}` per sim device. Browser mic →
  `AudioContext(16k)` capture worklet → WS → backend `AudioMixer(100 ms)` → `UdpAudioServer.Send` to
  every advertised endpoint (uplink); device UDP → `AudioMixer(100 ms)` → WS → ~150 ms browser ring
  buffer → playback worklet (downlink). Frames are 4-byte big-endian seq + PCM16LE mono 16 kHz (D6),
  byte-identical to the UDP frame. Mic is streamed only while the device's `recording` state is set,
  matching the WPF behavior.
- JSON-file persistence: `data/Devices.json` (sim devices) and `data/settings.json` (auto-accept).
- React UI: an audio gate that requests microphone access automatically on load (Chrome prompts
  without a gesture; a suspended AudioContext is resumed on the first page interaction). Once granted,
  audio is forced on for the whole app — the console shows the toolbar, real-device cards, sim-device
  cards (mic/speaker pickers, sessions auto-start), and the audio-config dialog. If the request is
  denied it offers Retry / Continue without audio.

Deferred: the AEC tool + spectrogram/recorder (Phase C).

> **Mic access needs a secure context.** Browsers only expose `getUserMedia`/device labels over HTTPS
> or `localhost`. Over plain HTTP to a LAN hostname the audio gate fails (with a "Continue without
> audio" escape that leaves the rest of the UI usable). Use the operator's TLS termination (D12), or
> `http://localhost:8081/` during dev. Output-device selection uses `AudioContext.setSinkId` (Chrome);
> other browsers fall back to the default sink.

## Running

Configuration is via environment variables (D14):

| Variable | Default | Notes |
|----------|---------|-------|
| `MQTT_HOST` | — | **Required** (broker hostname/IP). |
| `MQTT_PORT` | MQTT default | |
| `MQTT_USERNAME` / `MQTT_PASSWORD` | — | Optional broker credentials. |
| `HTTP_PORT` | `8081` | Kestrel binds `0.0.0.0:$HTTP_PORT` so the LAN hostname works. |
| `DATA_DIR` | `data` | Where `Devices.json` / `settings.json` are written. |

```sh
MQTT_HOST=192.168.1.10 dotnet run --project IntercomTestWeb
# then browse http://<this-host>:8081/
```

A `dotnet build`/`run` builds the SPA into `wwwroot` automatically (see the `BuildSpa` MSBuild
target). TLS is out of scope and owned by the operator (D12); this is a plain-HTTP service.

### In the KubeCoder environment

Run the **Run IntercomTestWeb** VS Code task, then open
`https://intercom-test.<env-id>.home/` (the task prints the URL). The task builds the SPA in the
dev container, which has Node, and runs the backend in the `dotnet` sidecar with
`-p:SkipSpaBuild=true`, because the sidecar has no Node. The port is published with TLS offloaded
(`.kubecoder/config.yaml` `ports:`), which gives the browser the secure context it needs before it
allows microphone access.

The broker, `mosquitto.mosquitto-prd.svc.cluster.local`, takes no anonymous client. The task logs in
as `$INTERCOM_TEST_MQTT_USERNAME` (default `intercom`), with the password from
`$INTERCOM_TEST_MQTT_PASSWORD` if the environment has it, and otherwise from a prompt in the task's
terminal. A wrong password shows in the log as "MQTT connection lost (reason NormalDisconnection)",
not as a refused login.

Each simulated device advertises the pod's IP and an ephemeral UDP port. Whether audio reaches that
endpoint has not been tested from KubeCoder. The server runs in the same cluster, but a real device
on the LAN needs a route to the pod network.

## Front-end development

For HMR while iterating on the React app, run the Vite dev server (it proxies `/api` and `/ws` to
the backend on `:8081`) and start the backend separately with the SPA build skipped:

```sh
cd IntercomTestWeb/ClientApp && npm install && npm run dev     # Vite on :5173
MQTT_HOST=192.168.1.10 dotnet run --project IntercomTestWeb -p:SkipSpaBuild=true
```

`npm run typecheck` runs `tsc` (the production `npm run build` uses esbuild and does not type-check).
