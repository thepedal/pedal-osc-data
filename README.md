# Pedal OSC Data

A ReBuzz **control machine** that exports song-global state over **OSC/UDP**:
transport, tempo, beat and bar phase, and the parameter values of a chosen
**set of machines**.

It is the "master" half of a ReBuzz → real-time video bridge. Its companion,
[**pedal-osc**](https://github.com/thepedal/pedal-osc), is an *effect* that taps
audio levels. The two are independent — neither requires the other at runtime —
and both send to the same UDP endpoint, where the receiver merges them by OSC
address.

Because it knows the sequencer's grid rather than inferring it from a waveform,
visuals driven by this are **locked to the beat**, not merely reacting to
loudness.

## What's new in v2.2

**Per-track parameter export.** Alongside a machine's global parameters, you can
now export its **track-group** parameters (the per-voice / per-channel values a
tracker-style machine automates per row) and choose **which tracks** with a
range picker in the settings window. Each exported track value gets its own
address, `/rebuzz/param/<machine>/<param>/<track>` (0-based track index), so a
receiver can drive a different visual per voice.

It is still **value-polling, not events** — the same model as the global export.
A per-track value re-set to the *same* number on consecutive rows reads as
unchanged (the note-retrigger case); this is ideal for automated or continuous
track parameters (a per-voice cutoff sweep, say) and is not a note-event source.
A song saved by v2.0/v2.1 loads unchanged (track selection defaults to empty).

## What's new in v2.1

The selection is no longer limited to what fits one UDP packet. The machine now
splits its exports across **as many bundles as it needs**, each under 1400
bytes, and sends them back to back every tick. Bundle 0 carries the version
stamp and the song block; every later bundle carries the version stamp and its
share of the parameters. The 16-machine cap is gone with the packet limit, and
the settings window no longer refuses a tick: its meter shows how many bundles
the selection takes and how full the last one is. Nothing changes on the wire
for a receiver that latches values by address, which is what the addressed-value
design was for; a song saved by v2.0 loads unchanged.

## What's new in v2.0

v1.3 exported a single contiguous slice of one machine's parameters, selected by
three rack parameters (`Machine`, `First Param`, `Params`) and a Debug-Console
spelunk to find indices. v2.0 replaces that with a **settings window**: pick any
machines and an **arbitrary subset** of each one's global parameters with
checkboxes. The old selection parameters are gone; the window is the whole
selection UI.

The selection is stored in **MachineState** (keyed by machine *name*, so it
survives machines being reordered across save/load) and restored in
`ImportFinished` once the song graph exists. Destination and `Beats/Bar` remain
rack parameters — they are the values that benefit from live, GUI-less editing.

## What it exports

Schema **v2**, one or more OSC bundles per send (~125 sends/sec), unchanged on
the wire since v2.0:

| Address | Value |
|---|---|
| `/rebuzz/v` | schema version (`2`) |
| `/rebuzz/song/beat` | phase within the beat, 0..1 |
| `/rebuzz/song/bar` | phase within the bar, 0..1 |
| `/rebuzz/song/bpm` | tempo |
| `/rebuzz/song/playing` | 1 = running, 0 = stopped |
| `/rebuzz/song/beatsperbar` | from the Beats/Bar parameter |
| `/rebuzz/param/<machine>/<param>` | global parameter value, normalised 0..1 |
| `/rebuzz/param/<machine>/<param>/<track>` | per-track parameter value, normalised 0..1 (v2.2) |

Machine and parameter names are lowercased and folded to `[a-z0-9_]`. Duplicate
addresses get a `_2`, `_3` suffix. `playing == 0` means **hold**, not reset —
phase freezes on stop by design.

Each bundle stays under 1400 bytes so it travels in one Ethernet frame without
IP fragmentation. When the selection outgrows that, the parameters continue in
further bundles sent immediately after the first; every bundle carries
`/rebuzz/v`, and only the first carries the `song/` block. All values of one
send are read before the first bundle goes out, so the bundles of a tick carry
one consistent snapshot. A receiver should latch per address and read the
newest value when it renders, as the reference receivers do; it must not assume
the song block and a given parameter share a packet.

## The settings window

Open the machine's parameter window to get a master/detail view:

- **Left — machines in song.** A checkbox includes a machine; the number shows
  how many of its params are selected.
- **Right — the selected machine's parameters.** Individual checkboxes, a search
  box, and All / None. Internal-type and zero-range params are hidden. If the
  machine has a **track group**, a second section lists its track parameters with
  its own All / None and an **"Export tracks [lo] to [hi]"** range editor
  (clamped to the live track count); the chosen range applies to every ticked
  track parameter of that machine.
- **Bottom — a live, *measured* meter.** The text gives the bytes per tick, the
  number of bundles that takes, and the parameter count; the bar shows how full
  the last bundle is, so it fills towards the 1400-byte frame and drops back as
  the next bundle opens. Sizes come from the real encoder, not an estimate.
  Colour follows the packet count: one bundle green, two to four amber, five or
  more red. Nothing is refused; the colour is there so a selection that has
  grown to hundreds of packets a second gets noticed. On loopback that costs
  nothing; on a LAN it is worth a thought.

Short machine names still pay: the machine name sits in every address, so
`cc81` costs a third less per parameter than `C-fader_02a1`. With one bundle you
get roughly 20–28 params; each further bundle adds about 32 more.

## Parameters (rack)

- **Beats/Bar** (1–16, default 4) — bar length for the bar-phase output.
- **Dst IP 1–4** (octets; default **192.168.0.0**; all four zero = loopback) and
  **Port +** (offset from 9000) — destination, shared with pedal-osc. Saves with
  the song, editable live. Point both machines at the same address to drive one
  receiver; set the last octet(s) to your receiver's LAN address.

## Build & deploy

Requires the .NET 10 SDK and a ReBuzz install providing `ReBuzz.dll` +
`BuzzGUI.Interfaces.dll`. **This project links `OscEncoder.cs` and
`OscConfig.cs` from the adjacent `pedal-osc` repo** (single source of truth for
the wire format), so it does not build from a standalone clone — clone
`pedal-osc` alongside, or pass `-p:PedalOscDir=<path>`.

```powershell
dotnet build .\pedal-osc-data.csproj -c Release
```

The build writes `Pedal OSC Data.NET.dll` into `%BuzzDir%\Gear\Generators`
(control machines are generators internally). Restart ReBuzz to pick up a newly
added machine.

## Trying it

```bash
cd receiver
pip install -r requirements.txt
python oscdump.py   # binds 0.0.0.0, so LAN senders are received
```

Add Pedal OSC Data to a song, play, and the `/rebuzz/song/...` block appears
immediately. Open the settings window, tick a machine and some of its params,
and the matching `/rebuzz/param/...` addresses appear within a second or two.

## Design notes

- `void Work()` (the control-machine signature) does **transport maths only** —
  it is on the audio thread. Selection lives off it entirely.
- Parameter enumeration happens on the **sender thread** (`Song.Machines` and
  `ParameterGroups` allocate on every access); resolved `IParameter` references
  are cached and refreshed on selection change or ~every 2 s.
- Reading a cached `IParameter.GetValue(track)` hits a `ConcurrentDictionary`,
  so the export never touches the audio thread.
- The resolver cuts the export list into bundles greedily, in selection order,
  measuring each candidate bundle with the shared encoder, so the plan can never
  disagree with the bytes sent. The sender then polls every export once and
  emits the planned bundles back to back. The plan is an immutable object
  swapped by reference, the same publication discipline as the selection.
- The order of the selection is the order on the wire. If a receiver ever has to
  cope with a lost packet, the parameters that matter most belong first.
- The settings window edits the machine's selection through method calls; the
  new selection is published to the sender thread by a volatile snapshot swap
  and picked up on the next resolve — the same discipline the machine already
  uses for its cached exports.

## Licence

GPL-3.0. See `LICENSE`.
