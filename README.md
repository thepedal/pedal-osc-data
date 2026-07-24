# Pedal OSC Data

A ReBuzz **control machine** that exports song-global state over **OSC/UDP**:
transport, tempo, beat and bar phase, and the parameter values of a chosen
machine.

It is the "master" half of a ReBuzz → real-time video bridge. Its companion,
[**pedal-osc**](https://github.com/thepedal/pedal-osc), is an *effect* that taps
audio levels from whatever routes into it. The two are independent — neither
requires the other at runtime — and both send to the same UDP endpoint, where
the receiver merges them by OSC address.

Because it knows the sequencer's grid rather than inferring it from a waveform,
visuals driven by this are **locked to the beat**, not merely reacting to
loudness.

## What it exports

Schema **v2**, one OSC bundle per send (~125/sec) to `127.0.0.1:9000`:

| Address | Value |
|---|---|
| `/rebuzz/v` | schema version (`2`) |
| `/rebuzz/song/beat` | phase within the beat, 0..1 |
| `/rebuzz/song/bar` | phase within the bar, 0..1 |
| `/rebuzz/song/bpm` | tempo |
| `/rebuzz/song/playing` | 1 = transport running, 0 = stopped |
| `/rebuzz/song/beatsperbar` | from the Beats/Bar parameter |
| `/rebuzz/param/<machine>/<param>` | parameter value, normalised to 0..1 |

Machine and parameter names are lowercased and folded to `[a-z0-9_]` so they are
valid OSC address elements. Duplicate parameter names get a `_2`, `_3` suffix.

`playing == 0` means **hold**, not reset — phase freezes on stop by design.

## Parameters

- **Beats/Bar** (1–16, default 4) — bar length for the bar-phase output. ReBuzz
  has no time signature, so this cannot be read from the host.
- **Machine** (0–127, default 0) — which machine to export parameters from,
  1-based in song order. `0` = none. The parameter **displays the machine's
  name**, so you can dial through the song rather than guessing an index.
- **First Param** (0–127, default 0) — index of the first global parameter to
  export. Also **displays the parameter's name** as you dial, so the list is
  browsable.
- **Params** (0–16, default 0) — how many global parameters to export, starting
  at First Param.

Only the *global* parameter group is exported. Per-track parameters (a tracker's
Note/Wave/Volume columns, for example) are pattern data rather than machine
state, and are not included.

The machine list is also written to the ReBuzz Debug Console (**Ctrl+D**)
whenever it changes, showing the index each machine occupies:

```
Pedal OSC Data - machines in song: 1=Master, 2=Pedal Tracker, 3=Pedal OSC <-- selected
```

The selected machine's full global parameter list is logged the same way, with
the exported window marked — this is how you find the index to put in
**First Param**:

```
Pedal OSC Data - Pedal Tracker globals (14): 0=Amp, 1=Offset, ... [11=Interpolation] ...   ([] = exported)
```

Resolve failures are reported there too, rather than being swallowed.

The 16-parameter cap keeps the bundle inside a single IP frame (worst case
measured at 1132 bytes against a ~1400-byte limit).

**Destination** is set by five more parameters, shared with pedal-osc: **Dst IP
1–4** (octets; all zero = loopback) and **Port +** (offset from 9000). It saves
with the song and is editable live. Point both machines at the same address to
drive one receiver.

## Build & deploy

Requires the .NET 10 SDK and a ReBuzz install providing `ReBuzz.dll` +
`BuzzGUI.Interfaces.dll`.

**This project links shared source from `pedal-osc`** — `OscEncoder.cs` is
compiled from that repo rather than duplicated, so the two machines can never
drift out of protocol compatibility. The default layout expects the repos to sit
adjacent:

```
ReBuzz_pedal_machines\
  Pedal OSC\pedalosc\OscEncoder.cs
  Pedal OSC Data\pedaloscdata\      <- this project
```

```powershell
dotnet build .\pedal-osc-data.csproj -c Release
```

Override the location if your layout differs:

```powershell
dotnet build .\pedal-osc-data.csproj -c Release -p:PedalOscDir=C:\path\to\pedalosc
```

The build writes `Pedal OSC Data.NET.dll` into `%BuzzDir%\Gear\Generators`
(control machines are typed as generators internally). Restart ReBuzz to pick up
a newly added machine.

## Trying it

```bash
cd receiver
pip install -r requirements.txt
python oscdump.py   # binds 0.0.0.0 by default, so LAN senders are received
```

`oscdump.py` lists every OSC address arriving, with live values — which is what
this machine needs, since its parameter addresses depend on your selection. Add
Pedal OSC Data to a song, play, and the `/rebuzz/song/...` block should appear
immediately. Set **Machine** to `1` and **Params** to `8` and the corresponding
`/rebuzz/param/...` addresses appear within a couple of seconds.

## Design notes

- `void Work()` (the control-machine signature) does **transport maths only** —
  it is on the audio thread with a ~5.33 ms per-chunk budget.
- Parameter enumeration happens on the **sender thread**, never in `Work()`:
  `Song.Machines` and `IMachine.ParameterGroups` are LINQ projections that
  allocate a fresh collection on every access. Resolved references are cached and
  refreshed about every two seconds.
- Reading a cached `IParameter.GetValue(track)` hits a `ConcurrentDictionary`,
  so it is cheap and thread-safe — the parameter export never touches the audio
  thread at all.
- All network I/O is on the background sender thread.

## Licence

GPL-3.0. See `LICENSE`.
