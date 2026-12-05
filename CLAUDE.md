# IntercomServer is run in the Intercom environment only

The server and IntercomTestWeb run in the Intercom firmware environment (`pvginkel/Intercom`),
beside the bench intercom, and nowhere else. That environment's `.kubecoder/config.yaml` carries
this repo, the `dotnet` toolchain, the test web's ports and the secrets. This repo's own
environment builds, tests and lints, and publishes no ports.

Start the test web with the **Run IntercomTestWeb** VS Code task. Without VS Code, run its two
commands from `.vscode/tasks.json` yourself: the SPA build in the dev container, then the backend
in the `dotnet` sidecar, with `MQTT_HOST=mosquitto.mosquitto-prd.svc.cluster.local` set. It serves
`https://intercom-test.<env-id>.home/`. To stop it, run
`cexec dotnet pkill -f '^/work/IntercomServer/IntercomTestWeb/bin/'`. The pattern is anchored on the
binary's path, so it does not match the `cexec` client's own command line.

The simulated devices take UDP 5103-5106 (`SIM_UDP_PORTS`). Ports 5101 and 5102 belong to the
firmware's echo test.

The secrets have `INTERCOM_TEST_*` names: the broker login and `INTERCOM_TEST_OPENAI_API_KEY`. Hand
them to a process under the app's own names (`MQTT_USERNAME`, `MQTT_PASSWORD`, `OPENAI_API_KEY`)
on its command line, never in the environment. A projected secret reaches every command, the test
suite included, and under those names the suite's in-process server would log in to the prd broker
and switch ChatGPT on.

# A targeted test run takes `--filter "FullyQualifiedName~<Class>"`

The whole suite, `kc project test`, runs over 400 tests in more than three minutes, past the Bash
tool's two-minute default. To run a part of it, give VSTest a filter:

```
cexec dotnet dotnet test IntercomServer.Tests/IntercomServer.Tests.csproj --filter "FullyQualifiedName~DecodingTests"
```

`~` matches a substring of the test's full name, `IntercomServer.Tests.<Class>.<Method>`, and the
terms combine with `&`, `|` and parentheses:
`--filter "FullyQualifiedName~DecodingTests&(FullyQualifiedName~An_M4A|FullyQualifiedName~An_abandoned)"`
runs those two theories' four cases in under half a minute, the build included.

xUnit v3's own `-- --filter-class <Class>` does not work here. The suite runs under VSTest
(`xunit.v3.mtp-off` with `xunit.runner.visualstudio`), which ignores it without a word and runs the
whole suite.

# A push to `main` is the production deploy

A push to `main` runs Firmware/IntercomServer. It tests the server, builds the image and pins it
into IntercomDeploy, and Argo CD then rolls it to prd. There is one deployment and no dev
instance. Ask the operator before you push.
