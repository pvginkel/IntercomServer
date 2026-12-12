# The web host: health, sign-in, the ambient tracks and app updates

The server's HTTP side: its port and probes, the Keycloak sign-in every `/api` route takes, the
ambient tracks it keeps in schemes and their API, and the update channel that publishes and serves
the app's releases. How the deploy publishes the port is pvginkel/IntercomDeploy's. The devices'
MQTT and UDP are in [`devices.md`](devices.md), the device routes, which start and stop the
ambient sound, in [`ambient-sound.md`](ambient-sound.md), and the occasional sound in
[`occasional-sound.md`](occasional-sound.md).

## The web host

ASP.NET Core's Kestrel, inside the server's host, listens on `HTTP_PORT` on every address. It
starts first, before the sounds are decoded and the MQTT connection is made, so it answers while
the server is still connecting to the broker. Its start logs `Now listening on: http://[::]:8080`.
The web host reads no `ASPNETCORE_` variable: `HTTP_PORT` alone sets its port.

The framework's own log reaches the server's at warnings and errors, besides that line, so a
request that goes well is not logged. The track store and the update channel log what they
change.

- **`GET /healthz`**, liveness: `ok`, 200, whenever the web host answers.
- **`GET /readyz`**, readiness: `mqtt: connected`, 200, once the server is connected to the
  broker and subscribed; `mqtt: disconnected`, 503, otherwise. Liveness does not depend on MQTT,
  so a broker outage, which the server recovers from on its own, never reads as a dead process.

## Sign-in

Every route under `/api` takes a Keycloak bearer token, `Authorization: Bearer <token>`, from the
realm `KEYCLOAK_ISSUER` names. A token is accepted when it is signed by one of the realm's keys,
which the server reads from the realm's discovery document at the first token, names that issuer
as its `iss` and `KEYCLOAK_AUDIENCE` among its `aud`, and has not expired.

A token's roles are its client roles on the audience's client alone,
`resource_access["<KEYCLOAK_AUDIENCE>"].roles`: realm roles and the roles of other clients count
for nothing. Each route asks for one role:

| Role | Who holds it | Routes |
| --- | --- | --- |
| `user` | the app's user | the schemes and their ambient tracks, `/api/schemes`, and the devices, `/api/devices` |
| `pipeline` | Jenkins' service account | the publish, `POST /api/app-releases` |

A request without a valid token answers 401, with an empty body and `WWW-Authenticate: Bearer`;
one whose token lacks the route's role answers 403, with an empty body. `/updates` asks for no
token, and one it is sent does not matter.

Under `/api`, a route's own refusal, any but 401 and 403, is `application/problem+json`, its
`detail` a sentence saying what is wrong, such as `The name 'RAIN' is taken, by enabled/Rain.m4a.`

## The ambient tracks

### On disk

The tracks are held in schemes, named sets of tracks, and the ambient and the occasional sound
play the active scheme's alone. They are files under `<DATA_DIR>/ambient`, which the server
creates at its start:

```
<DATA_DIR>/ambient/schemes/Default/enabled/Rain on the skylight.m4a
<DATA_DIR>/ambient/schemes/Default/occasional/Owl.m4a
<DATA_DIR>/ambient/schemes/Default/disabled/Kids singing.m4a
<DATA_DIR>/ambient/schemes/Christmas/enabled/Sleigh bells.m4a
<DATA_DIR>/ambient/active.json     {"scheme":"Default"}
<DATA_DIR>/ambient/.incoming/      uploads in progress
```

- **A scheme is a folder of `schemes/`**, named by its name, holding its tracks in three state
  folders. A new scheme is made empty, with its three folders, and not active. A scheme's rename
  renames its folder, its tracks with it, and its delete removes the folder and every track in it.
- **The active scheme** is the one `active.json` names. Setting another scheme active writes its
  name there, whole, to a temporary file renamed over the record, and logs `The ambient scheme
  <name> is active, from the players' next pick.` A rename of the active scheme keeps it active.
  A delete of the active scheme is refused, and the API sets a scheme inactive only by setting
  another active.
- **A track's name is its file name without its extension**, and its extension is its format's,
  as ffprobe names it: `m4a` for the MP4 family, `webm` for Matroska and WebM, and for any other
  the first name ffprobe gives the format (`mp3`, `wav`, `ogg`…).
- **A track's state is its folder** in its scheme: Ambient in `enabled/`, Occasional in
  `occasional/` and Disabled in `disabled/`. The ambient sound's random pick takes the active
  scheme's Ambient tracks alone, the occasional sound's its Occasional ones, and neither takes a
  Disabled track.
- **A name**, a scheme's or a track's, is 1 to 80 characters, with none of `/ \ : * ? " < > |`, no
  control characters and no space or dot at either end. A scheme's is unique among the schemes,
  ignoring case. A track's is unique within its scheme, across its three folders, ignoring case
  and extension, so two schemes can each hold a track of the same name. Every lookup by name
  ignores case.
- **An upload** is written under `.incoming/`, probed with ffprobe, and only then renamed into
  its scheme's `enabled/`, so a half-written upload is never a track. A new track is Ambient. The
  start deletes what an earlier process left in `.incoming/`.
- **Rename** is a rename in the track's folder, **a change of state** moves it to its new state's
  folder of its scheme, and **delete** removes it. They run under one lock, with the lists, a
  lookup, the changes of a scheme, the ambient and the occasional sound's pick and open of a
  track, and an upload's last step, the name check and the rename.
- **Duration** is ffprobe's, kept in memory by path until the file's modification time changes.
  So the first list or lookup of a scheme's tracks after a start probes each of its files once.

The folders are the data volume's, and can be written by hand. A folder of `schemes/` is a scheme
only when its name keeps the rules and no other folder of `schemes/` has its name, ignoring case.
A file in a scheme's folders is a track only when its name keeps the rules, no other file in the
scheme's folders has its name, and ffprobe reads an audio stream and a length in it. Any other
folder or file is left out of every list and lookup, and logged as a warning when it is first
found, `<path> is no ambient scheme. <why>` or `<path> is no ambient track. <why>`; its name is
still taken, for a new scheme or a rename of one, or within its scheme for an upload or a rename.
A scheme's folder that lacks a state folder lists the tracks of the others, and the folder is made
when a track moves into it.

`active.json` is `{"scheme":"<name>"}`. At a start that finds it naming no scheme there is,
holding no JSON, or holding no string `scheme`, no scheme is active until one is set active: the
start logs a warning, `No ambient scheme is active: <path> …`, and the ambient and the occasional
sound have no track to pick.

**The layout from before schemes**, the three state folders directly under `ambient/`, moves into
the scheme Default at the start. Every file and folder in them is renamed into the same state's
folder of Default, made where no scheme has its name, so a track keeps its bytes, its name and its
state. A file whose name Default's folders held before the move, ignoring case and extension,
stays where it is, with the warning `<path> stays where it is: the ambient scheme Default already
holds a file of its name, ignoring case and extension`. Each of the three folders left empty is
removed. A start that found anything in them logs `Moved today's ambient tracks into the scheme
Default: <n> from enabled/, <n> from occasional/ and <n> from disabled/`. Where `active.json` is
missing, or no scheme is left, Default, made where missing, is set active.

The server probes with the `ffprobe` on its `PATH`, which the image installs with FFmpeg. At its
start it logs `Found ffprobe <version>; the ambient tracks are in <folder>`, then, while a scheme
is active, `The ambient scheme <name> is active: enabled/ holds <n> files, occasional/ <n> and
disabled/ <n>`. A server whose ffprobe is missing stops at its start, with `ffprobe is missing:
…`.

### The API

Under `/api/schemes`, for the role `user`. A scheme is named in the path by its name,
URL-encoded, and a track in the path of its scheme by its name, URL-encoded. A scheme is answered
as JSON, `active` true for the active one alone:

```json
{"name":"Default","active":true}
```

A track is answered as JSON, its `state` one of `ambient`, `occasional` and `disabled`, and its
`duration` its length in seconds:

```json
{"name":"Rain on the skylight","state":"ambient","duration":134.2}
```

| Method and path | Request | Answer |
| --- | --- | --- |
| `GET /api/schemes` | | 200, a JSON array of every scheme, sorted by name, ignoring case |
| `POST /api/schemes` | JSON `{"name":"<name>"}` | 201, the scheme, empty and not active, with `Location: /api/schemes/<name, URL-encoded>` |
| `PATCH /api/schemes/{scheme}` | JSON: `name`, `"active": true`, or both | 200, the scheme as it now is |
| `DELETE /api/schemes/{scheme}` | | 204, an empty body: the scheme and every track in it are gone |
| `GET /api/schemes/{scheme}/tracks` | | 200, a JSON array of the scheme's tracks, sorted by name, ignoring case |
| `POST /api/schemes/{scheme}/tracks` | `multipart/form-data`: first the part `name`, then the part `file` | 201, the track, with `Location: /api/schemes/<scheme>/tracks/<name>`, each URL-encoded |
| `PATCH /api/schemes/{scheme}/tracks/{name}` | JSON: `name`, `state`, or both | 200, the track as it now is |
| `DELETE /api/schemes/{scheme}/tracks/{name}` | | 204, an empty body |
| `GET /api/schemes/{scheme}/tracks/{name}/audio` | `Range` optional | 200, or 206 for a range, the file, with `Accept-Ranges: bytes` |

Each track route acts within the scheme its path names, and a name in the path is matched
ignoring case; an answer, and an upload's `Location`, names a scheme as it is stored. A `PATCH`
of a scheme renames it and sets it active in one move, and a `PATCH` of a track renames it and
changes its state in one move; a field either leaves out, or sets to null, stays as it is.
Setting a scheme active makes the scheme active before it no longer so, and the ambient and the
occasional sound take their next track from it ([`ambient-sound.md`](ambient-sound.md),
[`occasional-sound.md`](occasional-sound.md)). The audio of a track is served whatever its state,
and its type comes from the file's extension:
`audio/mp4` for `m4a`, `audio/mpeg` for `mp3`, `audio/wav` for `wav`, `video/webm` for `webm`,
`application/octet-stream` for one with no known type. A download reads on to its end when the
track is renamed, moved or deleted meanwhile.

The errors, each a problem whose `detail` says which:

- **400**: a new scheme that is not a JSON object of a string `name`; a change of a scheme that is
  not a JSON object of a string `name`, a boolean `active` or both; `"active": false`; an upload
  that is not a form of `name`, then `file`; a change of a track that is not a JSON object of a
  string `name`, a string `state` or both; a `state` other than `ambient`, `occasional` and
  `disabled`, matched exactly; a name that breaks the rules; a file ffprobe reads no audio, or no
  length, in.
- **404**: no scheme has the name in the path, on the scheme routes and the track routes alike;
  no track of the scheme has the name.
- **409**: another folder of `schemes/` has the name a new scheme or a scheme's rename asks for;
  another file in the scheme's folders has the name an upload or a track's rename asks for; a
  delete of the active scheme.
- **413**: a file that holds more than `TRACK_MAX_BYTES`, or lasts longer than
  `TRACK_MAX_SECONDS`. Both limits are inclusive.

An upload into a scheme no scheme has is refused before its file is read. The upload route sets
no request size limit of its own: the file streams into the store, which stops reading it once it
holds more than `TRACK_MAX_BYTES`, and the route answers 413. Past a request size limit, Kestrel
would close the connection instead.

## App updates

The app's releases are `<DATA_DIR>/updates/<version_code>.apk`, and the server keeps the newest
three.

- **`POST /api/app-releases`**, for the role `pipeline`, publishes one: a form of `version_code`,
  a positive 32-bit integer in decimal digits, and `apk`, a non-empty file. It answers 201 with an
  empty body; 400 for a body that is no such form, or a field missing or malformed; 409 for a
  version code published already, writing nothing. The APK is written to a temporary file in the
  folder and renamed into place, so a half-written one is never offered, and the releases past
  the newest three are deleted. The route's request size limit is 128 MiB.
- **`GET /updates?action=version`**, with no token, answers the highest version code as
  `text/plain`, or an empty body with no release.
- **`GET /updates?action=download`**, with no token, answers that release's APK as
  `application/vnd.android.package-archive`, with
  `Content-Disposition: attachment; filename=<version_code>.apk`; 404 with no release.

Any other `action`, matched case-sensitively, or none, answers an empty 404. `/updates` takes no
token so that a build whose sign-in is broken can still update itself. A file in the folder not
named as a publish writes it (`012.apk`, `0.apk`, `beta.apk`) is not offered.

## Settings

Environment variables, read at the start; unset or empty, a setting takes its default. A value that
is not a number where the table asks for one, a limit that is not positive, or an issuer that is
not an HTTPS URL stops the server at its start, naming the setting.

| Variable | Default | Meaning |
| --- | --- | --- |
| `HTTP_PORT` | `8080` | The TCP port the web host listens on, on every address. |
| `KEYCLOAK_ISSUER` | none: required | The Keycloak realm's issuer URL, over HTTPS, exactly as its tokens carry it in `iss` (Keycloak's has no trailing slash). The server reads the realm's signing keys from its discovery document. |
| `KEYCLOAK_AUDIENCE` | `intercom-server` | The client the tokens are for: a token must name it in its `aud`, and its client roles on it are the server's roles. |
| `DATA_DIR` | `data` | The folder the server keeps its data in: the ambient tracks under `ambient/`, the app releases under `updates/`, the ChatGPT bridge's memories under `memories/` ([`CHATGPT_MCP.md`](CHATGPT_MCP.md)), and the settings set over MQTT in `settings.json` ([`occasional-sound.md`](occasional-sound.md#the-loudness)). |
| `TRACK_MAX_SECONDS` | `900` | The longest a track may last, in whole seconds, as ffprobe reads it. |
| `TRACK_MAX_BYTES` | `52428800` | The most bytes a track's file may hold: 50 MiB. |
