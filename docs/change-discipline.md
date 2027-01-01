# Change discipline

The rules every code change in this repo obeys. This is the doc `.aiworkflowrc` names as
`design_philosophy`: it is handed to every `code-writer`, `code-reviewer`, `plan-writer` and
`plan-reviewer` the pipeline dispatches, and a reviewer cites it when sending work back. It states
rules; what the server does is in its code, in [`devices.md`](devices.md),
[`ambient-sound.md`](ambient-sound.md), [`occasional-sound.md`](occasional-sound.md),
[`web-host.md`](web-host.md) and [`CHATGPT_MCP.md`](CHATGPT_MCP.md), and the architecture model in
[`architecture/architecture.yaml`](architecture/architecture.yaml).

## The wire contracts belong to the devices too

Nothing outside this repo imports its code, but four surfaces are read by systems this repo does
not own:

- **MQTT**: the `<prefix>/<id>/…` topics the devices publish under each prefix in
  `DEVICES_TOPIC_PREFIXES` (`intercom/client` and `toilet_automation` by default), the `…/set/…`
  topics the server publishes back under the device's own prefix (`Server.cs`, `Device.cs`),
  `intercom/server/set/…` and `intercom/server/devices/<id>/set/ambient` and
  `…/set/occasional_sounds`, which Home Assistant publishes, and what the server publishes,
  retained, for Home Assistant: `intercom/server/status`, `intercom/server/devices/<id>/state` and
  the discovery of each device's two switches and track sensor under `homeassistant/…`
  (`DeviceSwitches.cs`). Topic names, payload shapes, casing and enum strings are shared verbatim
  with the intercom and ToiletAutomation firmware and with Home Assistant. The JSON shapes the
  devices publish are the DTOs in `IntercomServer.Utils`.
- **UDP audio**: PCM in the format each device advertises as `audio_formats.out` (`Device.cs`), in
  20 ms chunks, each cut into the fewest datagrams of at most 1468 bytes of PCM, as equal as whole
  frames allow, each datagram a 4-byte big-endian packet index from the device's own counter and
  its payload (`AudioSender.cs`), paced in real time because the devices' jitter buffers are small
  (`AudioStreaming.cs`, and `OccasionalPlayer.cs` for the occasional sound), the ambient sound a
  prebuffer ahead (`AmbientPlayer.cs`).
  [`devices.md`](devices.md) has the details.
- **HTTP**: the web host's routes, which the app and Jenkins call: `/api/schemes`, each scheme's
  tracks under it, and `/api/app-releases` behind a Keycloak bearer token and a client role
  (`SchemeEndpoints.cs`, `TrackEndpoints.cs`, `AppReleaseEndpoints.cs`, `SignIn.cs`), and
  `/updates`, MyDownloadsServer's two-call update contract, with none. Paths, form fields and
  their order, JSON shapes and status codes are shared verbatim with them.
  [`web-host.md`](web-host.md) has the details. `/api/devices` (`DeviceEndpoints.cs`), behind a
  token too, is called by the tests and by hand, and [`ambient-sound.md`](ambient-sound.md) has it.
- **The deploy**: pvginkel/IntercomDeploy's chart sets the environment variables, prompt files and
  secret names production runs with. A setting the server has no default for, new or renamed,
  changes the chart in the same slice, or the pod crash-loops on the next roll:
  `ChatGptConfiguration.Validate` refuses a missing close-out prompt at startup. A setting whose
  default is in code, such as `HTTP_PORT` or `DEVICES_TOPIC_PREFIXES`, changes the chart only
  when production needs another value.
  IntercomDeploy's PreSync hook applies its Terraform, the Keycloak clients among it, from whatever
  reaches its `main`. So a commit there that changes anything under `terraform/`, or a
  `config/<stage>/*.tfvars`, reaches `main` only at a SHA a plan Job of stage `prd` has read on a
  topic branch. Any other commit changes nothing the hook applies and reaches `main` with no plan
  Job: the chart's, a README's, Jenkins' image pins and the revert of one. The test phase pushes a
  slice's commits there, through the plan Job where they need it
  ([`slice-test-plan.md`](slice-test-plan.md), step 2). After that push, no commit there changes
  `terraform/` or a `.tfvars`: what the run pushes later goes out with no plan Job.

Inside this repo, **fix the callers**: no shim, adapter or second code path that keeps an old shape
alive. A change to MQTT or UDP that the firmware must follow, or to the HTTP API that the app must
follow, is a breaking change: make it only where the slice's design says so. The firmware is a
consumer nobody here can update in the same commit: name the change in the close-out so the
operator can schedule the other side. The firmware is never waited on, watched or ordered from
here. The app, pvginkel/IntercomClient, is developed in this environment so that the server's API
and the app change in one session: the slice that changes a route the app or Jenkins calls changes
the app's calls or its `Jenkinsfile`'s publish, and `TrackServer` and `UpdateServer`, the local
servers its JVM tests run against, which answer the routes as [`web-host.md`](web-host.md) states
them. The app on the phone meets the new API from the server's deploy until it updates itself to
the release the slice's push of IntercomClient publishes
([`slice-test-plan.md`](slice-test-plan.md), step 5), and one that can no longer read `/updates` is
updated only by hand, from Jenkins.

## Devices by their id

The server addresses a device by its MQTT device id, the `<id>` of its topics, never by its IP
address. An IP is where a device happens to be today; an id is what the operator, Home Assistant and
the firmware all name it by.

## No tombstones

Delete replaced code completely. No "moved to X" comments, forwarding stubs, deprecated aliases,
commented-out blocks or unused settings and embedded resources. Superseded prose is rewritten, not
annotated; git history records what things used to be.

## No defensive coding

No `catch` that swallows an error, no drop-the-bad-input-and-keep-going path, no null-guard for a
condition the code already prevents, no silent fallback for configuration the server requires.
Configuration is checked once, at startup, and a bad value stops the process
(`ChatGptConfiguration.Validate` is the pattern).

**Boundary validation is the exception, and it is the point.** Validate what crosses in from
outside: MQTT payloads, UDP datagrams, HTTP requests, environment variables, files on the data
volume, OpenAI's and the MCP servers' answers. A device that goes offline or sends an unknown action
is an expected condition: the MQTT handler logs it and carries on with the next message, as
`Server.cs` does, rather than taking down the connection.

## Testability is critical

**Every change ships with its tests, and the suite pins behaviour before it changes.** A change to
the playback core, device discovery, packets, pacing, loop and cancel, the doorbell's reach or the
call state machine comes after a test that pins today's behaviour of what it touches.

**Real systems, no fakes**: an MQTTnet broker started in the test process, a localhost UDP
listener, a temporary data directory, the real FFmpeg, tokens signed by a key the tests make, and
an MCP server on localhost (`IntercomServer.Tests/Harness/TestMcpServer.cs`). The one stand-in is
for OpenAI: its Live API (`IntercomServer.Tests/Harness/FakeLive.cs`), which takes a session start and
answers none, or refuses it, so the suite pins how the server handles a start that hangs or fails,
with the account's voices beside it (`FakeVoices.cs`), which it lists, creates, holds or refuses.
The ChatGPT bridge's conversation with OpenAI is the one part not covered: the suite pins the
events the bridge sends and reads, never a session.

**The suite** is `IntercomServer.Tests`, on xUnit v3. `kc project test` runs it in the `dotnet`
sidecar, with the FFmpeg `kc project setup` installs there, and the Jenkins `Test` stage installs
FFmpeg and runs it before the image is built, so a red suite never deploys. A test starts the real
server, composed as production composes it, with
`await using var harness = await ServerHarness.StartAsync(settings)`: a broker, a Keycloak realm
(`ServerHarness.Issuer`, which signs the tests' tokens: `Issuer.TokenWithRoles("user")`), ports and
data directory of its own, and only the settings the harness gives it, which `settings` adds to or
overrides by their environment variable names, so ChatGPT is off. It drives the server as the
devices, Home Assistant, the app and Jenkins do, through the parts in
`IntercomServer.Tests/Harness/`: HTTP through `ServerHarness.SendAsync`, on the port the web host
bound, what the server publishes over MQTT through `ServerHarness.ObserveAsync`, and what it logs
through `ServerLog.Capture()`, which holds the log of the servers the test starts. Test classes
run in parallel, and a timing pin joins `PacingTests`, a collection that runs alone. Nothing marks
a message handled, so a check that something was *not* sent stands on a later positive
observation: a control device the same sound reached, or `ServerHarness.AssertSentNoCommandAsync`.

## Build the project, never the solution

Every build names a project: `IntercomServer/IntercomServer.csproj`, or the suite's
`IntercomServer.Tests/IntercomServer.Tests.csproj`, which references it. The solution also carries
IntercomTest, a Windows WPF harness that cannot build on Linux, so a solution-wide build is red by
construction. `.kubecoder/project.yaml` says why at length. IntercomTest is the operator's manual
tool, not a suite: a change keeps `IntercomServer.Utils`, which it shares, compiling for it, and
nothing here verifies that.

## The architecture model is hand-authored

`docs/architecture/architecture.yaml` is written here, by hand, and collected centrally. A change
that adds or removes an external edge (an interface, a dependency, an MQTT namespace) updates it in
the same slice, keeping the existing ids stable; `kc project lint` validates it against the
federation.

## Code conventions

- **Logging**: Serilog, a `private static readonly ILogger Logger = Log.ForContext<T>();` per class,
  structured placeholders (`{Device}`), messages as English sentences.
- **Configuration**: environment variables parsed in `Program.cs` onto plain `*Configuration`
  classes with `init` properties; no `IConfiguration` or `IOptions`. A default lives in one place.
- **Hosting**: Microsoft.Extensions.Hosting with ASP.NET Core's web host inside it, singletons
  injected through primary constructors, `internal` types, and hosted services started in
  registration order (the web host first, so the probes answer from the start). The web host reads
  no configuration source: Kestrel's port and every framework option are set in code.
- **Async**: `async`/`await` with a `CancellationToken` through every long-running path.
- **Comments**: XML doc comments on configuration classes and public types; inline comments say why,
  never what.
- **Line endings**: every text file is UTF-8 with LF endings and no byte-order mark. The
  `.gitattributes` (`* text=auto eol=lf`) turns a CRLF into LF when the file is committed, but nothing
  strips a byte-order mark. If an editor or tool saves a file with one, strip it before you commit.

## This is a public repo

IntercomServer is public on GitHub. No secrets, hostnames, IP addresses or other facts of the
operator's network go in code, tests, docs or commit messages. They live in the private
pvginkel/IntercomDeploy, and a secret's value lives in OpenBao, set by the operator, never by a
slice.
