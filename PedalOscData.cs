// PedalOscData.cs — part of Pedal OSC Data
// Copyright (C) 2026 thepedal
//
// This program is free software: you can redistribute it and/or modify it under
// the terms of the GNU General Public License as published by the Free Software
// Foundation, either version 3 of the License, or (at your option) any later
// version.
//
// This program is distributed in the hope that it will be useful, but WITHOUT ANY
// WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
// PARTICULAR PURPOSE. See the GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License along with
// this program. If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Buzz.MachineInterface;   // IBuzzMachine, IBuzzMachineHost, MachineDecl, ParameterDecl,
                               // MasterInfo   (WorkModes/Sample not needed - control machine)
using BuzzGUI.Interfaces;      // IBuzz, ISong, IMachine, IParameter, IParameterGroup,
                               // ParameterGroupType
using WDE.PedalOsc;            // OscEncoder - linked from the adjacent pedal-osc repo.
                               // The file declares its own namespace (WDE.PedalOsc), which
                               // wins over this project's RootNamespace, hence this using.

namespace WDE.PedalOscData
{
    /// <summary>
    /// Control machine ("void Work()" = WorkFunctionTypes.Control) that exports song-global
    /// state over OSC: transport, tempo, beat/bar phase, and the parameter values of a chosen
    /// machine. Companion to the Pedal OSC effect, which exports per-instance audio levels.
    /// Both send to the same UDP endpoint; the receiver merges them by address.
    /// </summary>
    [MachineDecl(Name = "Pedal OSC Data", ShortName = "OSCData", Author = "WDE",
                 InputCount = 0, OutputCount = 0)]
    public class PedalOscDataMachine : IBuzzMachine, IDisposable
    {
        // ---- wire config (compile-time for now; matches the Pedal OSC effect) ----
        const int    SendHz     = 125;
        const float  SchemaVersion = 2f;

        const string AddrVersion = "/rebuzz/v";
        const string SongPrefix  = "/rebuzz/song/";
        const string ParamPrefix = "/rebuzz/param/";

        // Keep the bundle inside a single IP frame (~1400 bytes). Song block is ~200 bytes;
        // each exported parameter costs roughly 40-60 bytes depending on name length.
        const int MaxExports = 16;

        // ---- parameters (>= 1 required or the machine fails to load; see Build 11.1) ----

        [ParameterDecl(Name = "Beats/Bar", Description = "Beats per bar, for the bar-phase output.",
                       MinValue = 1, MaxValue = 16, DefValue = 4)]
        public int BeatsPerBar { get; set; } = 4;

        [ParameterDecl(Name = "Machine", Description = "Which machine to export parameters from (1-based; 0 = none).",
                       MinValue = 0, MaxValue = 127, DefValue = 0)]
        public int MachineIndex { get; set; } = 0;

        [ParameterDecl(Name = "First Param", Description = "Index of the first global parameter to export (0-based).",
                       MinValue = 0, MaxValue = 127, DefValue = 0)]
        public int FirstParam { get; set; } = 0;

        [ParameterDecl(Name = "Params", Description = "How many global parameters to export, starting at First Param.",
                       MinValue = 0, MaxValue = MaxExports, DefValue = 0)]
        public int ParamCount { get; set; } = 0;

        // ---- destination (parameter-driven; persists with the song; see OscConfig.cs) ----

        [ParameterDecl(Name = "Dst IP 1", Description = "Destination IP octet 1 (0 = loopback).",
                       MinValue = 0, MaxValue = 254, DefValue = 0)]
        public int DstIp1 { get; set; } = 0;

        [ParameterDecl(Name = "Dst IP 2", Description = "Destination IP octet 2.",
                       MinValue = 0, MaxValue = 254, DefValue = 0)]
        public int DstIp2 { get; set; } = 0;

        [ParameterDecl(Name = "Dst IP 3", Description = "Destination IP octet 3.",
                       MinValue = 0, MaxValue = 254, DefValue = 0)]
        public int DstIp3 { get; set; } = 0;

        [ParameterDecl(Name = "Dst IP 4", Description = "Destination IP octet 4.",
                       MinValue = 0, MaxValue = 254, DefValue = 0)]
        public int DstIp4 { get; set; } = 0;

        [ParameterDecl(Name = "Port +", Description = "Destination port offset from 9000.",
                       MinValue = 0, MaxValue = 127, DefValue = 0)]
        public int PortOffset { get; set; } = 0;

        // ------------------------------------------------------------------
        // Transport frame. Published by the audio thread (Work), consumed by the sender.
        // Same 4-slot lock-free ring as the Pedal OSC effect: pre-allocated, no locks,
        // and a whole frame stays internally consistent across the handoff.
        // ------------------------------------------------------------------
        struct TransportFrame
        {
            public float BeatPhase;
            public float BarPhase;
            public float Bpm;
            public float Playing;
            public float BeatsPerBar;
        }

        const int SlotCount = 4;
        readonly TransportFrame[] _slots = new TransportFrame[SlotCount];
        volatile int _newest = 0;

        // ------------------------------------------------------------------
        // Resolved parameter exports.
        //
        // COLD PATH (sender thread): walking Song.Machines / IMachine.ParameterGroups
        // ALLOCATES on every access - both are LINQ projections rebuilt per call - so it must
        // never happen on the audio thread. Resolved here at low rate and cached.
        //
        // HOT PATH (sender thread): IParameter.GetValue(track) reads a ConcurrentDictionary,
        // so it is cheap and thread-safe. Only cached references are touched per send.
        // ------------------------------------------------------------------
        sealed class Export
        {
            public IParameter Param = null!;
            public string Address = "";
            public float Min;
            public float Span;      // MaxValue - MinValue, pre-divided guard applied
        }

        volatile Export[] _exports = Array.Empty<Export>();

        // Snapshot of song machine names, index-aligned to the Machine parameter (1-based).
        // Rebuilt on the sender thread during resolve; read by DescribeValue on the UI
        // thread. Volatile reference swap, so readers always see a complete array.
        volatile string[] _machineNames = Array.Empty<string>();

        // Global parameter names of the currently selected machine, for DescribeValue on
        // the First Param parameter. Same publication rule.
        volatile string[] _paramNames = Array.Empty<string>();

        int _resolvedMachine = -1;      // config the current _exports were built for
        int _resolvedFirst = -1;
        int _resolvedCount = -1;
        int _resolveTickCounter = 0;
        string _lastLoggedList = "";    // avoid spamming the Debug Console
        string _lastLoggedParams = "";

        readonly IBuzzMachineHost host;

        Thread? _sender;
        volatile bool _running;
        readonly OscSender _osc = new OscSender();

        public PedalOscDataMachine(IBuzzMachineHost host)
        {
            this.host = host;

            _running = true;
            _sender = new Thread(SenderLoop) { IsBackground = true, Name = "PedalOscDataSender" };
            _sender.Start();
        }

        // ------------------------------------------------------------------
        // AUDIO THREAD. Control machines are ticked first (Core 8) and ControlWork() is
        // called per chunk with valid MasterInfo. This does transport maths only - no
        // allocation, no locks, no I/O, and deliberately no parameter enumeration.
        // ------------------------------------------------------------------
        public void Work()
        {
            float beatPhase = 0f, barPhase = 0f, bpm = 0f, playing = 0f;
            int beatsPerBar = BeatsPerBar < 1 ? 1 : BeatsPerBar;

            // MasterInfo is only valid inside Work and parameter setters. ReBuzz refreshes it
            // before each Work batch (WorkManager.UpdateMasterAndSubTickInfoToHost).
            MasterInfo mi = host.MasterInfo;
            if (mi != null && mi.TicksPerBeat > 0 && mi.SamplesPerTick > 0)
            {
                bpm = mi.BeatsPerMin;

                // Absolute tick. Every getter on this path is a plain field read
                // (MachineCore.Graph, SongCore.Buzz, ReBuzzCore.Song, SongCore.PlayPosition),
                // so it is cheap and audio-thread safe. NOT everything on this graph is -
                // Song.Machines and IMachine.ParameterGroups both allocate. Do not add reads
                // here without checking the implementation first.
                int tick = 0;
                IBuzz? buzz = host.Machine?.Graph?.Buzz;
                if (buzz != null)
                {
                    playing = buzz.Playing ? 1f : 0f;
                    ISong? song = buzz.Song;
                    if (song != null) tick = song.PlayPosition;
                }

                float posInTick = (float)mi.PosInTick / mi.SamplesPerTick;

                int tpb = mi.TicksPerBeat;
                int tickInBeat = ((tick % tpb) + tpb) % tpb;
                beatPhase = (tickInBeat + posInTick) / tpb;

                int ticksPerBar = tpb * beatsPerBar;
                int tickInBar = ((tick % ticksPerBar) + ticksPerBar) % ticksPerBar;
                barPhase = (tickInBar + posInTick) / ticksPerBar;
            }

            int next = (_newest + 1) & (SlotCount - 1);
            _slots[next].BeatPhase   = beatPhase;
            _slots[next].BarPhase    = barPhase;
            _slots[next].Bpm         = bpm;
            _slots[next].Playing     = playing;
            _slots[next].BeatsPerBar = beatsPerBar;
            _newest = next;                       // volatile write publishes the slot
        }

        // ------------------------------------------------------------------
        // SENDER THREAD. Re-resolves exports when the config changes, polls cached
        // parameter refs, builds one bundle, sends one packet. All I/O lives here.
        // ------------------------------------------------------------------
        void SenderLoop()
        {
            int periodMs = Math.Max(1, 1000 / SendHz);
            var msgs = new List<(string, float)>(8 + MaxExports);

            while (_running)
            {
                _osc.Retarget(OscEndpoint.Host(DstIp1, DstIp2, DstIp3, DstIp4),
                              OscEndpoint.Port(PortOffset));

                // Re-resolve on config change, and re-check periodically (~every 2s) so a
                // machine added, removed or renamed in the song is picked up.
                int wantMachine = MachineIndex;
                int wantFirst = FirstParam;
                int wantCount = ParamCount;
                bool configChanged = wantMachine != _resolvedMachine
                                  || wantFirst != _resolvedFirst
                                  || wantCount != _resolvedCount;
                if (configChanged || (++_resolveTickCounter * periodMs) >= 2000)
                {
                    _resolveTickCounter = 0;
                    ResolveExports(wantMachine, wantFirst, wantCount);
                }

                TransportFrame f = _slots[_newest];   // volatile read, then one struct copy

                msgs.Clear();
                msgs.Add((AddrVersion, SchemaVersion));
                msgs.Add((SongPrefix + "beat", f.BeatPhase));
                msgs.Add((SongPrefix + "bar", f.BarPhase));
                msgs.Add((SongPrefix + "bpm", f.Bpm));
                msgs.Add((SongPrefix + "playing", f.Playing));
                msgs.Add((SongPrefix + "beatsperbar", f.BeatsPerBar));

                Export[] exports = _exports;          // volatile read of the cached set
                for (int i = 0; i < exports.Length; i++)
                {
                    try
                    {
                        // Hot path: ConcurrentDictionary read. Cheap and thread-safe.
                        int raw = exports[i].Param.GetValue(0);
                        float norm = (raw - exports[i].Min) / exports[i].Span;
                        if (norm < 0f) norm = 0f;
                        else if (norm > 1f) norm = 1f;
                        msgs.Add((exports[i].Address, norm));
                    }
                    catch { /* machine removed mid-poll; next resolve will drop it */ }
                }

                byte[] pkt = OscEncoder.EncodeBundle(msgs.ToArray());
                _osc.Send(pkt, pkt.Length);

                Thread.Sleep(periodMs);
            }
        }

        /// <summary>
        /// COLD PATH - sender thread only, never the audio thread. Song.Machines and
        /// IMachine.ParameterGroups are LINQ projections that allocate a fresh collection on
        /// every access, so this is done at ~0.5 Hz and the results cached.
        /// </summary>
        void ResolveExports(int machineIndex, int firstParam, int count)
        {
            _resolvedMachine = machineIndex;
            _resolvedFirst = firstParam;
            _resolvedCount = count;

            try
            {
                ISong? song = host.Machine?.Graph?.Buzz?.Song;
                if (song == null) { _exports = Array.Empty<Export>(); return; }

                var machines = song.Machines;                 // allocates - cold path only

                // Refresh the name snapshot used by DescribeValue and the console dump.
                var names = new string[machines.Count];
                for (int i = 0; i < machines.Count; i++) names[i] = machines[i].Name;
                _machineNames = names;
                LogMachineList(names, machineIndex);

                if (machineIndex < 1 || machineIndex > machines.Count)
                {
                    _paramNames = Array.Empty<string>();
                    _exports = Array.Empty<Export>();
                    return;
                }

                IMachine target = machines[machineIndex - 1]; // parameter is 1-based
                string mName = Sanitise(target.Name);

                IParameterGroup? global = null;
                foreach (var g in target.ParameterGroups)     // allocates - cold path only
                {
                    if (g.Type == ParameterGroupType.Global) { global = g; break; }
                }
                if (global == null)
                {
                    _paramNames = Array.Empty<string>();
                    _exports = Array.Empty<Export>();
                    return;
                }

                // Snapshot every global parameter name so the whole list is visible in the
                // console and on the First Param dial - the export window is only ever a
                // slice of this, and the slice is the thing that has been catching us out.
                var all = global.Parameters;
                var pNames = new string[all.Count];
                for (int i = 0; i < all.Count; i++) pNames[i] = all[i].Name;
                _paramNames = pNames;
                LogParamList(target.Name, pNames, firstParam, count);

                if (count < 1)
                {
                    _exports = Array.Empty<Export>();
                    return;
                }

                var list = new List<Export>(count);
                var seen = new HashSet<string>();
                for (int i = firstParam; i < all.Count; i++)
                {
                    if (list.Count >= count || list.Count >= MaxExports) break;

                    IParameter p = all[i];
                    if (p.Type == ParameterType.Internal) continue;

                    float span = p.MaxValue - p.MinValue;
                    if (span <= 0f) continue;                // degenerate range - skip

                    // Disambiguate duplicate parameter names so addresses stay unique.
                    string baseName = Sanitise(p.Name);
                    string name = baseName;
                    int suffix = 2;
                    while (!seen.Add(name)) name = baseName + "_" + suffix++;

                    list.Add(new Export
                    {
                        Param = p,
                        Address = ParamPrefix + mName + "/" + name,
                        Min = p.MinValue,
                        Span = span,
                    });
                }

                _exports = list.ToArray();
            }
            catch (Exception e)
            {
                // Previously swallowed silently, which hid real failures. Report once.
                _exports = Array.Empty<Export>();
                _resolvedMachine = -1;
                LogOnce(ref _lastLoggedParams, "Pedal OSC Data - resolve failed: " + e.Message);
            }
        }

        /// <summary>
        /// Write the machine list to the ReBuzz Debug Console (Ctrl+D) when it changes, so the
        /// index the Machine parameter expects is discoverable. Song.Machines order is not
        /// otherwise visible anywhere in the UI.
        /// </summary>
        void LogMachineList(string[] names, int selected)
        {
            var sb = new StringBuilder();
            sb.Append("Pedal OSC Data - machines in song: ");
            for (int i = 0; i < names.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(i + 1).Append('=').Append(names[i]);
                if (i + 1 == selected) sb.Append(" <-- selected");
            }
            LogOnce(ref _lastLoggedList, sb.ToString());
        }

        /// <summary>
        /// Write the selected machine's global parameter list with indices, marking the export
        /// window. This is what tells you the index to put in First Param.
        /// </summary>
        void LogParamList(string machineName, string[] pNames, int first, int count)
        {
            var sb = new StringBuilder();
            sb.Append("Pedal OSC Data - ").Append(machineName)
              .Append(" globals (").Append(pNames.Length).Append("): ");
            for (int i = 0; i < pNames.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                bool inWindow = count > 0 && i >= first && i < first + count;
                if (inWindow) sb.Append('[');
                sb.Append(i).Append('=').Append(pNames[i]);
                if (inWindow) sb.Append(']');
            }
            sb.Append("   ([] = exported)");
            LogOnce(ref _lastLoggedParams, sb.ToString());
        }

        void LogOnce(ref string last, string line)
        {
            try
            {
                if (line == last) return;
                last = line;
                host.Machine?.Graph?.Buzz?.DCWriteLine(line);
            }
            catch { /* logging must never break the sender */ }
        }

        /// <summary>
        /// Render the Machine and First Param values as names rather than bare indices.
        /// ReBuzz resolves this by name against the DescribeValueDelegate signature; returning
        /// null falls back to the default numeric rendering.
        /// </summary>
        public string? DescribeValue(IParameter parameter, int value)
        {
            if (parameter == null) return null;

            if (parameter.Name == "Machine")
            {
                if (value <= 0) return "(none)";
                string[] names = _machineNames;           // volatile read of a complete array
                if (value <= names.Length) return value + ": " + names[value - 1];
                return value + ": (no machine)";
            }

            if (parameter.Name == "First Param")
            {
                string[] pNames = _paramNames;
                if (value < pNames.Length) return value + ": " + pNames[value];
                return value + ": (past end)";
            }

            return null;
        }

        /// <summary>
        /// Make a string safe for an OSC address element. OSC reserves space and
        /// # * , / ? [ ] { } - everything outside [a-z0-9_] is folded to '_'.
        /// </summary>
        static string Sanitise(string s)
        {
            if (string.IsNullOrEmpty(s)) return "unnamed";
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (c >= 'a' && c <= 'z') sb.Append(c);
                else if (c >= 'A' && c <= 'Z') sb.Append((char)(c + 32));
                else if (c >= '0' && c <= '9') sb.Append(c);
                else sb.Append('_');
            }
            return sb.Length == 0 ? "unnamed" : sb.ToString();
        }

        // ------------------------------------------------------------------
        // Teardown. Confirmed in the engine source: MachineManager.DeleteMachine ->
        // ManagedMachineHost.Release() calls Dispose() on IDisposable machines.
        // ------------------------------------------------------------------
        public void Dispose()
        {
            _running = false;
            try { _sender?.Join(200); } catch { }
            _osc.Dispose();
            _exports = Array.Empty<Export>();
        }
    }
}
