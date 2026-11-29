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

The app runs in the Intercom firmware environment only, beside the bench intercom. That
environment's `.kubecoder/config.yaml`, in `pvginkel/Intercom`, carries IntercomServer, the `dotnet`
toolchain, the ports and the secrets below; IntercomServer's own environment has none of them.

Run the **Run IntercomTestWeb** VS Code task, then open
`https://intercom-test.<env-id>.home/` (the task prints the URL). The task builds the SPA in the
dev container, which has Node, and runs the backend in the `dotnet` sidecar with
`-p:SkipSpaBuild=true`, because the sidecar has no Node. The port is published with TLS offloaded
(that `config.yaml`'s `ports:`), which gives the browser the secure context it needs before it
allows microphone access.

The broker, `mosquitto.mosquitto-prd.svc.cluster.local`, takes no anonymous client. The task logs in
with `$INTERCOM_TEST_MQTT_USERNAME` and `$INTERCOM_TEST_MQTT_PASSWORD`, which that `config.yaml`
projects from the catalog keys `mosquitto-username` and `mosquitto-password`. A refused login shows
in the log as "MQTT connection lost (reason NormalDisconnection)", not as "not authorized".

A simulated device advertises the endpoint the server and the real devices send its audio to. By
default that is this host's first network address and an ephemeral UDP port, as in the WPF app. In
KubeCoder that would be the pod IP, which the LAN cannot route to, so a real intercom's audio would
never arrive. The task therefore sets:

| Variable | Value | Notes |
|----------|-------|-------|
| `SIM_ADVERTISE_HOST` | `<env-id>.home` | Advertised instead; resolved to IPv4 once at startup. It is the environment's load-balancer address. |
| `SIM_UDP_PORTS` | `5103-5106` | The UDP ports that `config.yaml` publishes there; the echo test holds 5101 and 5102. Each device takes the first free one. Ports and ranges, comma-separated. |

Set both or neither. With every port taken, adding a device fails, and so does startup when
`Devices.json` holds more devices than ports.

That breaks a ChatGPT conversation from a simulated device. The server takes a device's microphone
audio only from the endpoint the device advertises (`IntercomServer/ChatGpt/Conversation.cs`), and a
simulated device's packets reach the server from the pod IP, not from the load balancer's address. The
**ChatGPT mode** checkbox on a simulated device's card fixes that for that device. It advertises the
pod endpoint (the pod IP and the same port) instead, and republishes the configuration. With it on,
the server hears the device, but a physical intercom's audio cannot reach it. Switch it between calls,
because a conversation reads the endpoint when it starts. The setting is kept in `Devices.json`. The
checkbox only shows when `SIM_ADVERTISE_HOST` is set, since otherwise the two endpoints are the same.

## Calibrate

**Calibrate**, on a real intercom's card, finds the resonance of the intercom's case and proposes a
playback notch for it. The backend switches the intercom to its raw microphone, plays three log
sweeps from 80 Hz to 2 kHz through its speaker, records the microphone, and finds the peak between
150 and 350 Hz. It proposes the notch's frequency, gain and Q, fitted to that peak. The gain is
capped at −10 dB, and a capped notch is centred on the detected peak. Where the peak stands out by
less than 6 dB, it proposes the notch off (0 dB). The popup plots the response with and without the
proposed notch. OK pushes the intercom's audio config with all three notch fields set to the
proposal. Cancel pushes nothing, and stops a run that is still going.

A run takes about a minute and restarts the intercom twice. First it pushes the intercom's own audio
config with the audio processing (AEC, NS, AGC), both auto volumes and the notch off. Turning the
processing off restarts it. It then sets the volume to 0.8 and plays the sweeps at that volume, out
loud. At the end it puts back the volume and the audio config exactly as it read them, and that
restarts the intercom again. It restores after a failure, a cancel or the app's stop too. A run
reports `done` only once the intercom's state confirms the restore. If it cannot confirm it, the run
fails with a message that the intercom may still be in its measurement configuration. Push its audio
config and volume by hand then.

The run is the backend's, so closing the page does not stop it; Cancel does. One run goes at a time,
on any device. It refuses an intercom that is offline or recording, since recording means a call or a
conversation is on. Should a call or a conversation switch the recording off or restart it mid-run,
the run fails rather than analyse a broken recording. The REST API is `POST`, `DELETE` and `GET` on
`/api/devices/{id}/calibration`, and each status change also goes out as a `calibration` event on
`/ws/events`.

The intercom sends its microphone to a UDP port that the run borrows from the simulated devices' pool
(`SIM_UDP_PORTS`, at `SIM_ADVERTISE_HOST`) and returns when it ends. When simulated devices hold
every port, Calibrate does not start. Without the pool it takes an ephemeral port at this host's
address, as a simulated device does.

Each run leaves its data in `$DATA_DIR/calibrations/<UTC start>-<device id>/`: `recording.wav` (the
raw microphone at 16 kHz, gaps zero-filled), `stream.wav` (the sweeps as sent), `result.json` (the
analysis) and `run.json` (its last status, what it pushed, and the microphone's packet counts and
payload sizes).

## Front-end development

For HMR while iterating on the React app, run the Vite dev server (it proxies `/api` and `/ws` to
the backend on `:8081`) and start the backend separately with the SPA build skipped:

```sh
cd IntercomTestWeb/ClientApp && npm install && npm run dev     # Vite on :5173
MQTT_HOST=192.168.1.10 dotnet run --project IntercomTestWeb -p:SkipSpaBuild=true
```

`npm run typecheck` runs `tsc` (the production `npm run build` uses esbuild and does not type-check).
