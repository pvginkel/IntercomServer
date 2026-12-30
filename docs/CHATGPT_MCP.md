# ChatGPT voice assistant & MCP tools

This intercom can hold a spoken conversation with ChatGPT on OpenAI's **Live API**, and you can
give that assistant extra abilities by plugging in **MCP servers**.

## How a user starts a conversation

- **Long‑press** the button on a device that is idle (not in a call, not ringing,
  not being dialed) → the device starts a ChatGPT voice conversation. Only an intercom
  can: one that lists `intercom` in its `capabilities`, or, publishing none, advertises an
  `audio_formats.in` (see [`devices.md`](devices.md#intercoms-and-the-doorbell)). The button of
  a device that is no intercom does nothing. The conversation also needs the device's
  `audio_formats.in` and `out` in mono 16-bit PCM at 8 to 192 kHz: without them the server logs
  a warning and starts none.
- **Short‑press** that same device's button to end it, or say *"goodbye"*: the assistant then
  hangs up through its `end_conversation` tool (see *Tools* below).
- Conversations are **per device and concurrent**: several devices can talk to ChatGPT
  at the same time, and other devices can still call each other. The only restriction is
  that a device which is in a conversation is **not rung** by incoming calls until it
  hangs up (a conversation keeps no doorbell from it).

## Enabling the feature

The feature is **off** until an OpenAI API key is present. Configuration is read
from environment variables (same style as the existing `MQTT_*` settings). A missing close-out
prompt, a voice's description that cannot be read, or a close-out or start timeout of zero or below,
stops the server at its start, naming the setting.

| Variable | Required | Default | Meaning |
| --- | --- | --- | --- |
| `OPENAI_API_KEY` | **yes** | — | OpenAI API key. When empty the whole feature is disabled. |
| `CHATGPT_MODEL` | no | `gpt-live-1.1` | The Live model the voice runs on (see *The voice and the backend*). |
| `CHATGPT_BACKEND_MODEL` | no | `gpt-6-luna` | The model the voice delegates to, which runs the tools. |
| `CHATGPT_VOICE` | no | `marin` | The voice the model speaks with, one the Live API offers; fixed for the session. Not used when `CHATGPT_VOICE_FILE` is set. |
| `CHATGPT_VOICE_FILE` | no | — | Path to a description of a voice the server has OpenAI create and speaks with (see *A voice from a description*); read at startup. A file that is missing or is not a description stops the server at its start. |
| `CHATGPT_INSTRUCTIONS_FILE` | no | — | Path to the voice's prompt; read at startup. When unset, or the file cannot be read (logged as a warning), a built‑in one is used. May contain the `{NOW}`, `{MEMORIES}` and `{DEVICE_NAME}` placeholders (see *The two prompts*). |
| `CHATGPT_BACKEND_INSTRUCTIONS_FILE` | no | — | Path to the backend's prompt; read at startup, as the voice's is, with a built‑in one in its place and the same placeholders. |
| `CHATGPT_CLOSE_OUT_PROMPT_FILE` | **yes** (when enabled) | — | Path to a file containing the free‑form instruction for the backend's last turn, the **close‑out** (see *The close-out* below); read at startup. **Required** whenever `OPENAI_API_KEY` is set — there is no built‑in default, and the app refuses to start without it. |
| `CHATGPT_CLOSE_OUT_TIMEOUT_SECONDS` | no | `30` | Hard cap on the background close‑out (see *The close-out* below). Generous by default because close‑out may make MCP tool calls (e.g. sending an email). Must be greater than zero. |
| `CHATGPT_START_TIMEOUT_SECONDS` | no | `10` | Time limit on OpenAI's start of a conversation's session (see *How a conversation runs*). A start takes a second or so; one OpenAI does not answer within the limit fails, logged as an error, and the device is reset. Must be greater than zero. |
| `CHATGPT_LIVE_URL` | no | `wss://api.openai.com/v1/live/sessions` | The Live API's address, a `ws://` or `wss://` one. Production leaves it unset; the test suite points it at a stand-in for OpenAI. |
| `CHATGPT_VOICES_URL` | no | `https://api.openai.com/v1/audio/voices` | The address of the OpenAI account's voices, an `http://` or `https://` one. Production leaves it unset; the test suite points it at a stand-in for OpenAI. |
| `CHATGPT_LOCALE` | no | host culture | Culture used to format substituted values such as `{NOW}` (e.g. `nl-NL`). |
| `MCP_CONFIG_FILE` | no | `mcpservers.json` | Path to the MCP server list (see below). |
| `DATA_DIR` | no | `data` | Root folder for the server's persistent data, the ambient tracks, the app's releases and the settings among it ([`web-host.md`](web-host.md)). The model's memories live in a `memories/` sub-folder (see *Memory* below). |
| `CHATGPT_DEBUG_AUDIO_DIR` | no | — | Debugging only: when set, each conversation whose session starts writes four WAV files into this directory, named by the time it started, the device and the capture: the microphone as the device sent it, at its rate (`_mic_`); what the model was handed, at the session's rate (`_model_input_`); the audio received from OpenAI, at the session's rate (`_received_`); and what the device was sent, at its rate (`_sent_`). |

The server's UDP audio endpoint is a general (non‑ChatGPT) setting:

| Variable | Required | Default | Meaning |
| --- | --- | --- | --- |
| `AUDIO_PORT` | no | `5004` | UDP port the server listens on for inbound device audio. |
| `AUDIO_HOST` | no | auto‑detected LAN IPv4 | The address devices stream their audio to. **Must be reachable by the devices.** Behind NAT or a Kubernetes LoadBalancer set this to the external/LB IP — auto‑detection returns this host's own NIC address, which inside a Kubernetes pod is the (unreachable) pod IP. |

## How a conversation runs

Under the hood the server opens the conversation, tells the device to stream its microphone (over
UDP) to an audio endpoint the server exposes, and starts a session of OpenAI's Live API over a
WebSocket (`wss://api.openai.com/v1/live/sessions`), authenticated with `OPENAI_API_KEY`. The
model's spoken reply streams back to the device over the same path used for ring tones.

OpenAI takes a second or so to start the session, and the server waits for it off its MQTT
handler, so every device's messages are handled meanwhile: a doorbell, another device's call, or
the device's own short press, which hangs up the conversation as it starts. A start OpenAI does not
answer within `CHATGPT_START_TIMEOUT_SECONDS` fails, as one OpenAI refuses does, and the device is
reset, unless the device has hung up in the meantime: then its hang-up has reset it already, and a
conversation it has started since is left as it is.

A session runs at one PCM rate in both directions: 16 kHz for a microphone at or below 16 kHz,
24 kHz for any other. The microphone is resampled to that rate where it differs, so an intercom's
16 kHz microphone goes in as it is, and the model's audio is resampled to the device's
`audio_formats.out` where that differs. Both of the device's formats must be mono 16-bit PCM at 8
to 192 kHz; for a device that advertises anything else, the server logs it and starts no
conversation.

The session starts with what Live fixes for its whole life: the Live model, the voice's prompt,
the audio rate, the voice, and the backend it delegates to, with the backend's model, prompt and
tools. It starts with no input, so the model does not speak first: she never greets, and the
caller speaks first. A greeting on the device's echo canceller, fresh at the call's start, talked
over the caller's opening command and cost it. A call in which the caller says nothing stays
silent: the server has no idle timeout, so it runs until the device's short press, or until OpenAI
ends the session or the connection drops, which frees the device.

### The microphone

The conversation keeps the device's microphone from the moment it is opened, before the device is
told to record, so what the user says while the session starts is not lost: once the session is
up, the server sends what it kept, then each packet as it comes, one at a time in the order the
packets arrived. Each datagram is the device's 4-byte big-endian packet index, then its PCM. A
packet whose index is behind one already taken came out of order and is left out of the model's
input, and the indices a packet skips are counted as lost. Every other packet reaches the model as
it arrived, loud or quiet, with no delay. A datagram from anywhere but the device's endpoint, or
without whole 16-bit samples, is not taken.

Once the microphone stops going to the model, the server logs one line on it: its packets, how
many were lost and how many out of order, and their RMS level at the 10th percentile, the median,
the 90th percentile and the loudest. The line holds no audio.

Two ways the model can stop hearing the device are logged. A send to Live that has not returned
within 5 s is logged as a warning naming the session, which the log ties to its device when OpenAI
starts it, the message's type, and whether the send is in the socket, waiting for OpenAI to read
the connection, or queued behind the send that is; once it ends, a second warning says how long it
took. The UDP audio server, which receives every device's microphone, logs an error when its
receive loop stops on anything but the server's shutdown. Nothing is received after that, so no
conversation hears its device until the server restarts.

### What the model heard and said

Live transcribes the user's speech, and the server logs each of the user's turns at Information
level, as `ChatGPT heard the user at <device> say: <transcript>`. A turn ends once 2.5 s pass with
no new fragment of transcript, or when the conversation is torn down.

Live also transcribes the model's own speech, each fragment with its times from the session's
start, and the server logs each of its responses at Information level beside the user's turns, as
`ChatGPT said to the user at <device>, <start> to <end> ms into the session: <transcript>`. A
response ends at a gap of 1 s in the model's speech by those times, once 2.5 s pass with no new
fragment, or when the conversation is torn down. The times set what the model said against the
audio, such as whether it spoke over the user's first words.

### The reply

The model's audio arrives in real time, the silence between replies included, and is played to the
device with 150 ms buffered ahead, to ride out the jitter of OpenAI's delivery. When the user talks
over a reply, Live stops its own speech, and the reply stops at the device that much later. The
moment the live phase ends, what is buffered is dropped and the device is sent nothing more. The
device's ambient sound pauses from the session's start to the conversation's end
([`ambient-sound.md`](ambient-sound.md)).

## The voice and the backend

A conversation runs on two models. The **voice**, the Live model `CHATGPT_MODEL`, listens and
speaks, and is given no tools. It delegates to a **backend**, `CHATGPT_BACKEND_MODEL`, through Live's
Responses delegation: the backend works out what the voice hands it, with the tools (see *Tools*
below).

### The two prompts

Each model reads a prompt of its own: the voice `CHATGPT_INSTRUCTIONS_FILE`, the backend
`CHATGPT_BACKEND_INSTRUCTIONS_FILE`. Since only the backend has tools, `end_conversation` among
them, the voice's prompt is where it is told what to hand on: remembering things, searching the
web, the home's integrations and hanging up. The built‑in voice prompt does so.

Both prompts may include the placeholder **`{NOW}`**, which is replaced at the start of each
conversation with the current date and time on the server's local clock, the time zone `TZ`
names, as a natural, culture-specific long date + time (with `CHATGPT_LOCALE=nl-NL`, a
Dutch-formatted date like *"… 7 juni 2026 15:45"*). It is substituted per conversation, so the
time is always current rather than frozen at startup.

They may also include **`{MEMORIES}`**, replaced (per conversation) with a Markdown list of the
stored memories — see *Memory* below. With no memories yet it becomes empty.

And **`{DEVICE_NAME}`**, replaced (per conversation) with the device's configured name. When the
device reports no name, it falls back to the device id.

The close-out prompt is handed to the backend as it is written, with no placeholder filled in.

### A voice from a description

The Live API offers voices for some languages only, and one that is not made for the language spoken
can be heard to have a foreign accent, also when the prompt asks for a native one. For a language it
does not offer, such as Dutch, the server has OpenAI create a voice from a description, in the file
`CHATGPT_VOICE_FILE` names:

```json
{
  "name": "Intercom Nederlands",
  "prompt": "The voice in words: its age, pitch, warmth and pace, and its accent.",
  "script_hint": "A few sentences the voice is modelled on, in the language it speaks."
}
```

At its start the server looks the voice up in the OpenAI account of `OPENAI_API_KEY`, and creates it
when the account does not have it, which takes OpenAI some 20 s. The voice's name there is `name` and
a fingerprint of `prompt` and `script_hint`, so a restart finds the voice it created before, and a
changed description is a new voice. The old one stays in the account, which holds up to 100 such
voices. OpenAI does not say that one description gives the same voice twice, so another account's, or
one created again after it was deleted, may sound different.

The rest of the server does not wait for the voice. A conversation does, within
`CHATGPT_START_TIMEOUT_SECONDS`. A voice that could not be set up is logged as an error and fails the
conversation, which never speaks with another voice in its place, and the next conversation tries
again. The voice's own prompt, `CHATGPT_INSTRUCTIONS_FILE`, asks for the same accent.

## Tools

The backend starts every conversation with:

- **`web_search`**, OpenAI's hosted web search, which the backend runs itself. The server logs
  each search: `The backend searched the web for <device>: <query>`.
- **`end_conversation`**, which hangs up: the conversation ends once the backend's response that
  called it has ended and its calls are answered.
- The four **memory tools** (see *Memory* below).
- The **tool search** over the MCP servers (see *On‑demand tool loading* below), when one of them
  has tools.

The web search aside, the server runs every tool the backend calls: OpenAI sends the call over
the conversation's session, and the server answers it there. Once a backend response has ended and
its calls are all answered, the server has the backend continue its turn, unless one of them was
`end_conversation`. A tool that fails
is answered `The tool failed.`; its error goes to the server's log and never to OpenAI, since it
can name an MCP server's address.

## Plugging in an MCP server

> **The app is the MCP client.** It connects to *your* MCP servers privately over
> HTTP and hands their tools to the backend model as function tools: a tool's name, description
> and the schema of its arguments, never a server's address or token. Your MCP servers are
> **never** handed to OpenAI and are **never** exposed to the public internet — when the
> backend calls a tool, OpenAI asks *this server*, and this server calls your MCP server
> locally and returns the result.

Adding an MCP server is a **config change only — no code**:

1. Create a file called `mcpservers.json` next to the server binary (or point
   `MCP_CONFIG_FILE` at it). See [`mcpservers.example.json`](../mcpservers.example.json).

   ```json
   {
     "servers": [
       {
         "name": "home",
         "url": "http://homeassistant.local:8123/mcp/",
         "description": "Home Assistant: control lights, climate, scenes and read sensors."
       },
       {
         "name": "google",
         "url": "http://10.0.0.5:9000/mcp",
         "description": "Google Workspace: Gmail, Calendar, Contacts, Drive and Tasks."
       }
     ]
   }
   ```

   | Field | Required | Meaning |
   | --- | --- | --- |
   | `name` | yes | A short label, unique per server. Used to namespace its tools **and** as the join key to its auth token (see below). |
   | `url` | yes | The MCP server's HTTP endpoint (Streamable HTTP or SSE — auto‑detected). |
   | `description` | no | What the server is for. Shown to the backend in the tool search (alongside the server's tool names) so it knows when to load the server (see *On‑demand tool loading* below). **Strongly recommended for large servers** — with it absent the backend has only the `name` and the bare tool names to go on. |

   **Authentication is supplied from the environment, not this file.** For each server,
   the app looks up an environment variable named `MCP_TOKEN_<NAME>`, where `<NAME>` is the
   server's `name` uppercased with `-` turned into `_` (so `trello` → `MCP_TOKEN_TRELLO`,
   `home-assistant` → `MCP_TOKEN_HOME_ASSISTANT`). When that variable is set, its value is sent
   **verbatim** as the `Authorization` header on every request; when it is unset, the server is
   left unauthenticated. The value is the *full* header including the scheme — e.g.
   `Bearer abc…` or `Basic abc…` — so the scheme lives in the secret store, not in code. Because
   `name` is the join key, keep server names stable.

2. Restart the server. On startup the log shows what was discovered:

   ```
   Registered MCP tool home_toggle_light (home -> toggle_light)
   Registered 134 MCP tool(s) across 5 server(s); 5 of them found through the tool search.
   ```

3. That's it. The backend can now call those tools during a conversation. Each tool
   is exposed to it as `{name}_{tool}` (sanitised to letters/digits/`_`/`-`,
   truncated to 64 characters) so two servers can expose tools with the same name
   without colliding.

### On‑demand tool loading

Tool **definitions** (name, description, JSON schema) cost context tokens on every turn. With
hundreds of tools across several servers that baseline becomes large, so MCP tools are **not**
handed to the backend up front.

Instead, the backend starts with one **tool search** that the server answers itself (Live's
`tool_search`, with `execution: "client"`). Its description lists every server that has tools, as
`- <name>: <description>. Its tools: <tool names>.` (names only — not their schemas, which is the
cost on‑demand loading exists to defer), so the backend can route on the concrete capabilities.
When it needs a server, it calls the tool search with that server's name. The server answers with
*that server's* actual tools, which the backend calls as its turn continues and can call from then
on, for the rest of the conversation. A search that names no known server is answered with no
tools and logged as a warning. When no server has tools, there is no tool search.

The trade‑off is **one extra round‑trip** the first time each server is used — noticeable as a
short pause in a spoken conversation — in exchange for a much smaller, cheaper baseline. A
per‑server **`description`** still matters: together with the listed tool names it is what the
backend sees when choosing what to load.

### Notes & limitations

- **Transport:** remote **HTTP** MCP servers (Streamable HTTP / SSE). The official
  [`ModelContextProtocol`](https://github.com/modelcontextprotocol/csharp-sdk)
  C# SDK is used as the client. (stdio/subprocess servers are not wired up; expose
  them over HTTP if you need them.)
- **Approvals:** tool calls run automatically (no approval prompt) — appropriate
  for tools you already trust and run yourself.
- **Secrets:** `mcpservers.json` holds no credentials — tokens come from the
  `MCP_TOKEN_<NAME>` environment variables instead. The file is still git‑ignored as
  deployment‑specific config; commit `mcpservers.example.json` instead.

## Memory

The model can remember things across conversations. Memories are stored in a `memories/`
sub-folder of `DATA_DIR` (default `data/memories`) — a flat list of Markdown files, no
subfolders, each named by its **slug**, which must end in `.md`. The **first line** of the
file is its title, used as the summary. Four function tools are exposed to the backend:

| Tool | Arguments | Behaviour |
| --- | --- | --- |
| `list_memories` | — | Returns a Markdown list of `- [summary](slug)` for every memory. |
| `get_memory` | `slug` | Returns the full Markdown content of that memory. |
| `put_memory` | `slug`, `content` | Creates or overwrites the memory. Validated: the slug must end in `.md` and be a plain file name (no paths), and the first line of `content` must be a non‑empty title. |
| `delete_memory` | `slug` | Deletes that memory. |

The prompt placeholder **`{MEMORIES}`** is replaced at the start of each conversation
with the current `list_memories` output, e.g.:

```
- [Groceries to buy](groceries.md)
- [Wifi password](wifi.md)
```

So the model sees what it has remembered, and can `get_memory` by slug to read the details.
The folder is plain `.md` files, so you can read and edit them yourself.

## The close-out

When a conversation's live phase ends — the user hangs up, or the backend calls
`end_conversation` — the device is freed at once and, in the background, the conversation is
closed out in its Live session: the backend is handed one last turn, driven by the *close-out
prompt*. The prompt is free-form and the turn keeps the backend's tools (memory, web search, the
tool search and any MCP server's tools already loaded), so the close-out can actually *finish
work* the user asked for on their way out:

> *"Send an email to Alice saying I'll be ten minutes late — thanks, bye."* → the user hangs up →
> in the background the backend loads the Google server's tools (if it hadn't already), drafts the
> mail and sends it, then persists anything worth remembering — all without holding the line open.

The close-out goes in this order. The last of the microphone is sent and the input muted, so Live
hears silence from then on. Once the session has settled, the backend is handed the close-out
prompt as a developer message and starts its turn. Once the session has settled again, the server
closes it. Settled means a whole 2.5 s with no fragment of the user's transcript and no backend
response starting or ending, and nothing in hand: no response running, no call unanswered and no
turn waiting to start. Live transcribes the user's last words after the hang-up, and the voice can
hand them to the backend itself, so the first wait lets the backend read the conversation to its
end, and the second lets the work under way finish, since closing the session cancels what the
backend has queued. Nothing reaches the freed device. `end_conversation` stays among the tools,
answered `Error: the call has already ended.`

This is possible because each conversation holds an **MCP lease** that keeps its server
connections open until the conversation is fully disposed, i.e. *after* the close-out — not at
hang-up. A conversation whose session has already ended, such as one dropped by a network error,
skips the close-out.

The close-out is capped so a stuck backend can't keep a session open forever — 30 seconds by
default, configurable with `CHATGPT_CLOSE_OUT_TIMEOUT_SECONDS`. A close-out that runs past it is
abandoned with a warning in the log, and the conversation disposed.

The close-out prompt is **required** when the feature is enabled — there is no built-in default,
and the app refuses to start without `CHATGPT_CLOSE_OUT_PROMPT_FILE`. A typical prompt asks the
model to carry out any deferred request and then save anything worth remembering for next time.
