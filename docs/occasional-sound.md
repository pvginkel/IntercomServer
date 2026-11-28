# Occasional sound

Now and then, inside a window of the day, the server plays a track set to Occasional, once, on a
speaker drawn at random among the idle ones: one sound at a time for the whole house. The tracks
are the ones the server keeps under `<DATA_DIR>/ambient`, in [`web-host.md`](web-host.md), where
a track is set to Occasional; with none set to Occasional, the player plays nothing. Nothing of
it shows in Home Assistant or in `GET /api/devices`, whose `track` is the ambient sound's
([`ambient-sound.md`](ambient-sound.md)): the server's log names each sound.

## A moment

- **The wait.** The player waits a time drawn at random, anew each time, from
  `OCCASIONAL_WAIT_MIN_SECONDS` to `OCCASIONAL_WAIT_MAX_SECONDS`, then meets a moment, and draws
  the next wait only once that moment is over: its sound has ended, or it played none. The first
  wait starts with the server.
- **The window.** A moment plays a sound only from `OCCASIONAL_WINDOW_START` until
  `OCCASIONAL_WINDOW_END`, the start included and the end not, on the server's local clock (see
  [Settings](#settings)). The window lies within one day, and bounds when a sound starts: one
  started before its end plays on past it. A moment outside it does nothing and logs nothing.
- **The track** is the next of the round. A round is the Occasional tracks not yet played in it,
  read from the store at each moment, so a track set to Occasional mid-round joins it and one set
  to another state leaves it. The pick is at random among them, and runs with the open of the
  track's file under the track store's lock, so the track picked is the one played. Once every
  one has played, a new round starts, whose first is not the last one played unless it is the
  only Occasional track. The round is kept in memory alone, so a restart starts a new one.
- **The speaker** is drawn at random among the idle speakers. A speaker is a device the server
  knows under `DEVICES_TOPIC_PREFIXES` ([`devices.md`](devices.md)), under
  `AMBIENT_TOPIC_PREFIXES` or not and an intercom that is not `enabled` among them, that is
  online, advertises an endpoint the server can parse and an `audio_formats.out` of mono 16-bit
  PCM at 8 to 192 kHz, and is not named in `OCCASIONAL_EXCLUDED_DEVICES`. With no speaker idle,
  the moment is skipped, logging `No speaker is idle, so this moment plays no occasional sound`,
  and the track keeps its turn.
- **The turn.** Once its speaker is drawn, the track has had its turn in the round, whatever then
  becomes of its sound.

A moment that fails in any other way is logged as an error, and the next wait is drawn.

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
- **The level.** The gain brings the track's integrated loudness to `OCCASIONAL_LOUDNESS_LUFS`,
  held down so that its sample peak stays at −1 dBFS or below. The sound's start logs `Playing
  occasional track <track> on device <device_id> at a gain of <gain> dB`.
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
| `OCCASIONAL_EXCLUDED_DEVICES` | none | Device ids the player never plays on, comma-separated, each entry trimmed. Each is one topic level: not empty, and holding no `/`, `+` or `#`. |
| `OCCASIONAL_LOUDNESS_LUFS` | `-20` | The integrated loudness, in LUFS, every occasional sound is levelled to. |

The server's local clock is the time zone `TZ` names, as the .NET runtime reads it. The same
clock stamps the server's log and gives ChatGPT's `{NOW}` ([`CHATGPT_MCP.md`](CHATGPT_MCP.md)).
