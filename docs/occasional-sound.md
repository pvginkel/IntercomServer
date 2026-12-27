# Occasional sound

Now and then, inside a window of the day, the server plays a track set to Occasional, once, on a
speaker drawn at random among the idle ones: one sound at a time for the whole house. A
[trigger](#a-trigger) plays one now, on a speaker drawn or on a device it names. The tracks
are the active scheme's, of those the server keeps under `<DATA_DIR>/ambient`, in
[`web-host.md`](web-host.md), where a track is set to Occasional; with none of the active
scheme's set to Occasional, the player plays nothing. In Home Assistant each device has a switch,
["Occasional sounds"](#the-switch), which while off keeps the device out of the draw. The sounds
themselves show neither there nor in `GET /api/devices`, whose `track` is the ambient sound's
([`ambient-sound.md`](ambient-sound.md)): the server's log names each one.

## A moment

- **The wait.** The player waits a time drawn at random, anew each time, from
  `OCCASIONAL_WAIT_MIN_SECONDS` to `OCCASIONAL_WAIT_MAX_SECONDS`, or until a trigger cuts it
  short, then meets a moment, and draws the next wait only once that moment is over: its sound
  has ended, or it played none. The first wait starts with the server.
- **The window.** A moment plays a sound only from `OCCASIONAL_WINDOW_START` until
  `OCCASIONAL_WINDOW_END`, the start included and the end not, on the server's local clock (see
  [Settings](#settings)). The window lies within one day, and bounds when a sound starts: one
  started before its end plays on past it. A moment outside it does nothing and logs nothing,
  unless a trigger met it.
- **The track** is the next of the round. A round is the active scheme's Occasional tracks not
  yet played in it, read from the store at each moment, so a track set to Occasional mid-round
  joins it and one set to another state leaves it. The pick is at random among them, and runs
  with the open of the track's file under the track store's lock, so the track picked is the one
  played. Once every one has played, a new round starts, whose first is not the last one played
  unless it is the only Occasional track. A round is of one scheme: once another is set active,
  the next pick starts a new round of it, its first any of its Occasional tracks. The round is
  kept in memory alone, so a restart starts a new one.
- **The speaker** is drawn at random among the idle speakers. A speaker is a device the server
  knows under `DEVICES_TOPIC_PREFIXES` ([`devices.md`](devices.md)), whatever its
  `capabilities` and an intercom that is not `enabled` among them, that is online, advertises
  an endpoint the server can parse and an `audio_formats.out` of mono 16-bit PCM at 8 to
  192 kHz. One whose [switch](#the-switch) is off is never drawn. With no speaker idle, or none
  of the idle ones switched on, the moment is skipped, logging `No speaker is idle, so this
  moment plays no occasional sound`, and the track keeps its turn.
- **The turn.** Once its speaker is drawn, the track has had its turn in the round, whatever then
  becomes of its sound.

A moment that fails in any other way is logged as an error, and the next wait is drawn.

## A trigger

A trigger meets a moment now. IntercomTestWeb's **Play Occasional Sound** button, beside
**Doorbell**, publishes the first of these, and each intercom's **Play Occ. Sound** the second,
with the payload `true`:

| Topic | Plays on |
| --- | --- |
| `intercom/server/set/play_occasional_sound` | a speaker drawn at random among the idle ones |
| `intercom/server/devices/<device_id>/set/play_occasional_sound` | the device `<device_id>` |

- **Now.** A trigger cuts the wait short, and its moment plays whatever the window. It is
  otherwise a moment like any other: the round's next track, its turn taken once its speaker is
  drawn, a moment skipped as above when no speaker is idle, and the next wait drawn once it is
  over.
- **On a device.** A trigger that names a device plays on it, whatever its [switch](#the-switch)
  says, while the server knows it and it is a speaker, and idle. When it is not,
  nothing plays, the track keeps its turn, and the server logs the warning `Device <device_id>
  <why>, so the trigger plays no occasional sound on it`, where why is `is not known to the
  server`, `is offline`, `advertises no audio endpoint the server can parse`, `advertises no
  audio_formats.out the server can send` or `is busy`.
- **One at a time.** A trigger while a moment is under way, from the end of its wait until its
  sound has ended, plays nothing and is not kept for later: it logs `A moment of the occasional
  sound is under way, so the trigger plays nothing`. One with no track of the active scheme set
  to Occasional logs `No track is set to Occasional, so the trigger plays no occasional sound`.
- **The log.** Each trigger logs, as it comes, `Received a trigger of the occasional sound`, and
  `on device <device_id>` after it when it names one.
- **Ignored.** A retained trigger would play again each time the server subscribes, so it is
  ignored, logging `Ignoring the retained trigger <payload> on <topic>`, as a payload other than
  `true` is, with a warning.

The MQTT handler only hands a trigger on: its moment runs on the player's own task, so a decode
holds up none of the server's other messages.

## The switch

"Occasional sounds" is a switch on each device's page in Home Assistant, beside "Ambient sound"
and for the same devices: [`ambient-sound.md`](ambient-sound.md#the-home-assistant-switches) has its
discovery, its topics and when it comes and goes. It is a setting, not the sound: turning it on
starts nothing.

- **Off** keeps the device out of the draw, whether the wait or a trigger that names no device
  met the moment. The moments come at the same pace, and play on the other devices. With every
  device off, each moment is skipped, as one with no idle speaker is.
- **On until it is set off**, for every device, one the server meets for the first time included.
- **From the next draw.** A sound already playing as the switch goes off plays to its end, and so
  does one whose speaker is drawn and whose track is still being decoded.
- **Nothing else** reads it: a trigger that names the device plays on it, and the doorbell, calls,
  the ChatGPT replies and the ambient sound play as they do on any device.
- **Kept.** The server keeps what is set in `<DATA_DIR>/settings.json`, beside
  [the loudness](#the-loudness), by device id: `{"occasional_sounds": {"<device_id>": false}}`.
  It holds across a restart of the server, and when the device announces itself again, one that
  was removed included. At its start the server logs the devices that are off, `The occasional
  sounds are off on devices ["<device_id>"], as <path> keeps it`. What the file holds of a device
  that is neither `true` nor `false`, or an `occasional_sounds` that is no JSON object, is ignored
  at the start with a warning, and leaves the device on.

## The loudness

The loudness every occasional sound is levelled to is a setting the server keeps at run time,
not in its environment. IntercomTestWeb's **Occasional Loudness** slider, beside **Play Occasional
Sound**, sets it.

- **The set.** `intercom/server/set/occasional_loudness` with a loudness in LUFS, from `-60` to
  `-10`, whole or fractional, such as `-23.5`, sets it, and the server logs `The occasional sound's
  loudness is <loudness> LUFS from its next sound`. A payload that is not such a number is
  ignored, logging the warning `Ignoring the occasional loudness <payload> on <topic>, which is not
  a loudness from -60 to -10 LUFS`. A retained set would set it again each time the server
  subscribes, over whatever was set since, so it is ignored, logging `Ignoring the retained
  occasional loudness <payload> on <topic>`.
- **From the next sound.** A sound takes the loudness its start finds: one playing keeps its
  level.
- **Kept.** The server keeps it in `<DATA_DIR>/settings.json`, as `{"occasional_loudness": -23.5}`,
  beside what the [switches](#the-switch) are set to. Each set writes the file whole to a
  temporary file and renames it over the last, so it holds across a restart. The file holds only
  what has been set: never set, the loudness is −20 LUFS. A file that holds no JSON object is
  ignored at the start with a warning naming it, and so is a loudness that is no number from −60
  to −10: the loudness is then −20 until it is set, and the next set writes the file without what
  was ignored.
- **Published.** The server publishes it, retained, on `intercom/server/state`, as
  `{"occasional_loudness": -23.5}`: at each connect, before it subscribes, and at each set. That
  is where IntercomTestWeb reads it.

## Idle

A speaker is idle when it has:

- no ambient playback: none starting, playing, paused or fading out;
- no doorbell, ring or rejected tone playing to it, and no ChatGPT conversation, from its start
  to its end;
- no part in a call: it is not calling, ringing or in a call.

## The sound

- **The decode.** One FFmpeg run decodes the whole track into the speaker's format and measures
  its loudness, as the ambient sound's does. A track FFmpeg cannot decode, or one that decodes to
  no audio, plays nothing, and logs the warning `The occasional track <track> does not play on
  device <device_id>: <why>`.
- **The level.** The gain brings the track's integrated loudness to [the
  loudness](#the-loudness), whole, but never by more than +30 dB: silence, and a track too quiet
  for FFmpeg's meter, measure at its floor, −70 LUFS. A track shorter than 400 ms, the meter's
  block, is measured as the one block that holds it, as if silence followed it. A look-ahead
  limiter then keeps every sample at −1 dBFS or below: its gain comes down in a straight line
  over the 5 ms ahead of a sample that would pass −1 dBFS, to just what that sample needs, and
  goes back up with a time constant of 100 ms. A track whose peaks stand far above its loudness,
  as a short, sharp sound's do, so plays as loud as the rest rather than held below the target,
  and one that needs no limiting is the gain's alone. The sound's start logs `Playing
  occasional track <track> on device <device_id> at a gain of <gain> dB to <loudness> LUFS: it
  measures <measured> LUFS with a peak of <peak> dBFS, and the limiter takes up to <reduction> dB
  off it`, the peak the track's own before the gain.
- **The stream** sends the track once, from its start to its end, with no fade and no prebuffer:
  paced in real time from its first 20 ms chunk, each to the endpoint the device advertises at
  that moment. Its end logs `Ended occasional track <track> on device <device_id>`, whatever
  ended it.
- **An early end.** The sound ends, with the rest unsent, once the device is offline or removed,
  advertises no endpoint or another format, or the server shuts down, whose shutdown waits for
  it. Each logs why.

## Giving way

Calls and rings come first. An occasional sound ends, with nothing more sent and not to resume,
once its speaker is idle no more, and at once when an ambient start makes a playback on its
speaker, whether that start then plays or is refused. It logs `Device <device_id> is busy, so its
occasional sound gives way`, then its end, and its track's turn stands.

Nothing of it goes out once a doorbell, ring, rejected tone or ChatGPT reply has begun to play
to the speaker. The call state and a ChatGPT conversation are read at each chunk, 20 ms apart.

## Settings

Environment variables, read at the start; unset or empty, a setting takes its default. A value
not of the form the table asks for stops the server at its start, and so does a value the table
does not allow, naming the setting.

| Variable | Default | Meaning |
| --- | --- | --- |
| `OCCASIONAL_WINDOW_START` | `08:00` | The time of day, as `HH:mm` on the server's local clock, from which a sound may start. It must be earlier than `OCCASIONAL_WINDOW_END`. |
| `OCCASIONAL_WINDOW_END` | `21:00` | The time of day, as `HH:mm`, from which no sound starts. |
| `OCCASIONAL_WAIT_MIN_SECONDS` | `1200` | The shortest wait before a moment, in whole seconds: 1 or more. |
| `OCCASIONAL_WAIT_MAX_SECONDS` | `1800` | The longest wait before a moment, in whole seconds: from `OCCASIONAL_WAIT_MIN_SECONDS` to 4294967. |

The loudness and the devices the player may draw are no environment variables: they are set over
MQTT, by [the loudness](#the-loudness)'s topic and each device's [switch](#the-switch).

The server's local clock is the time zone `TZ` names, as the .NET runtime reads it. The same
clock stamps the server's log and gives ChatGPT's `{NOW}` ([`CHATGPT_MCP.md`](CHATGPT_MCP.md)).
