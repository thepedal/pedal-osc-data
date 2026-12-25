using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Buzz.MachineInterface;   // IBuzzMachine, IBuzzMachineHost, MachineDecl, ParameterDecl, MasterInfo
using BuzzGUI.Interfaces;      // IBuzz, ISong, IMachine, IParameter, IParameterGroup, ParameterGroupType,
                               // IMachineGUI, IMachineGUIFactory, IMachineGUIHost
using WDE.PedalOsc;            // OscEncoder / OscSender / OscEndpoint - linked from the adjacent pedal-osc repo.

namespace WDE.PedalOscData
{
    /// <summary>
    /// GUI factory. ReBuzz discovers this by reflection over the assembly (no MachineDecl reference
    /// needed) and calls CreateGUI when the machine's parameter window is opened. Pattern lifted
    /// verbatim from Pedal Patcher (PedalPatcher.CMachineGUIFactory).
    /// </summary>
    public class PedalOscDataGUIFactory : IMachineGUIFactory
    {
        public IMachineGUI CreateGUI(IMachineGUIHost host) { return new GUI(); }
    }

    /// <summary>
    /// Control machine ("void Work()") that exports song-global state over OSC: transport, tempo,
    /// beat/bar phase, and the parameter values of a chosen SET of machines. Companion to the Pedal
    /// OSC effect, which exports per-instance audio levels. Both send to the same UDP endpoint; the
    /// receiver merges them by address.
    ///
    /// v2.0 change: the single (Machine, First Param, Params) parameter triple of v1.3 is replaced
    /// by a name-keyed selection of machines with an arbitrary subset of each machine's global
    /// parameters, edited in the settings window (GUI.xaml) and persisted in MachineState.
    ///
    /// v2.1 change: the selection is no longer capped by one packet. The resolver splits the export
    /// list into as many bundles as it needs, each under SafeBundleBytes, and the sender sends them
    /// back to back every tick. Bundle 0 carries the version stamp and the song block; every later
    /// bundle carries the version stamp and its share of the parameters. A receiver that latches
    /// per address (the whole point of the addressed-value design) cannot tell the difference. The
    /// 16-machine cap went with it: it only existed to keep the single packet honest.
    ///
    /// v2.2 change: per-track parameter export. Alongside each machine's chosen Global-group params,
    /// the selection can carry chosen Track-group params plus one inclusive track range [lo..hi];
    /// the resolver emits one address per (track param x track in range),
    /// /rebuzz/param/&lt;machine&gt;/&lt;param&gt;/&lt;track&gt;, polling GetValue(track). The range is picked in the
    /// settings window and clamped to the live TrackCount at resolve time. Still value-polling, not
    /// events: a per-track value re-set to the same number reads as unchanged (the Note-parameter
    /// retrigger case the MIDI machine hit) - fine for automated/continuous track params.
    /// </summary>
    [MachineDecl(Name = "Pedal OSC Data", ShortName = "OSCData", Author = "WDE",
                 InputCount = 0, OutputCount = 0)]
    public class PedalOscDataMachine : IBuzzMachine, IDisposable
    {
        // ---- wire config (compile-time; matches the Pedal OSC effect) ----
        const int    SendHz        = 125;
        const float  SchemaVersion = 2f;

        const string AddrVersion = "/rebuzz/v";
        const string SongPrefix  = "/rebuzz/song/";
        const string ParamPrefix = "/rebuzz/param/";

        // Each bundle must fit one IP frame without fragmentation: 1500-byte Ethernet MTU less the
        // IP and UDP headers is 1472, and 1400 leaves room for VLAN tags or a VPN. Since v2.1 this
        // caps a single bundle, not the selection: the resolver splits across bundles instead of
        // trimming. On loopback it is only a convention, but a song should not break when it is
        // pointed at a render box over the LAN, so the same split applies everywhere.
        const int SafeBundleBytes = 1400;

        // ---- parameters (>= 1 required or the machine fails to load; Build 11.1) ----
        // Selection is NOT a parameter any more (it is structured + GUI-edited -> MachineState,
        // Build 14.3 case 3). Only Beats/Bar and the destination stay as parameters, precisely
        // because they are the values that benefit from live, GUI-less editing (Build 14.1).

        [ParameterDecl(Name = "Beats/Bar", Description = "Beats per bar, for the bar-phase output.",
                       MinValue = 1, MaxValue = 16, DefValue = 4)]
        public int BeatsPerBar { get; set; } = 4;

        [ParameterDecl(Name = "Dst IP 1", Description = "Destination IP octet 1 (all four 0 = loopback).",
                       MinValue = 0, MaxValue = 254, DefValue = 192)]
        public int DstIp1 { get; set; } = 192;

        [ParameterDecl(Name = "Dst IP 2", Description = "Destination IP octet 2.",
                       MinValue = 0, MaxValue = 254, DefValue = 168)]
        public int DstIp2 { get; set; } = 168;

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
        // Transport frame ring - unchanged from v1.3. Published by the audio thread (Work),
        // consumed by the sender. Pre-allocated, lock-free, whole frame stays consistent.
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
        // Selection model.
        //
        // The AUTHORITATIVE selection is a name-keyed list (machine name -> chosen param names),
        // edited on the UI thread and published to the sender thread by a volatile snapshot swap -
        // the same publication discipline the exports and name arrays already use. Index keying was
        // rejected: Song.Machines order is not stable across save/load or add/remove, so a persisted
        // index-keyed list would silently point at the wrong machines after any reorder.
        // ------------------------------------------------------------------
        sealed class SelEntry
        {
            public string Machine = "";
            public string[] Params = Array.Empty<string>();          // chosen GLOBAL-group param names

            // Per-track export. TrackParams are names chosen from the machine's TRACK group; the
            // one inclusive range [TrackLo..TrackHi] says which tracks to emit them for. The range
            // is machine-level because TrackCount is a property of the track group, shared by every
            // track parameter in it. Stored as the user picked it and clamped to the live TrackCount
            // at resolve time, so a range saved against a wider track count simply covers fewer
            // tracks until the count grows back.
            public string[] TrackParams = Array.Empty<string>();
            public int TrackLo = 0;
            public int TrackHi = 0;
        }

        // Immutable snapshot; swapped wholesale. Readers (sender thread) always see a complete array.
        volatile SelEntry[] _selection = Array.Empty<SelEntry>();
        volatile int _selectionEpoch = 0;   // bumped on every edit and on load

        // ------------------------------------------------------------------
        // Resolved exports (sender thread builds; hot path reads cached refs).
        // ------------------------------------------------------------------
        sealed class Export
        {
            public IParameter Param = null!;
            public string Address = "";
            public float Min;
            public float Span;
            public int Track;   // which track to poll; 0 for global-group params (one track only)
        }

        /// <summary>
        /// The resolved send plan: the exports in selection order, cut into bundles. ChunkStart[c] is
        /// the index of the first export in bundle c; bundle c runs to ChunkStart[c+1] or the end.
        /// There is always at least one bundle (the song block alone). Immutable; swapped wholesale.
        /// </summary>
        sealed class Plan
        {
            public static readonly Plan Empty = new Plan(Array.Empty<Export>(), new[] { 0 }, new[] { 0 });
            public readonly Export[] Exports;
            public readonly int[] ChunkStart;
            public readonly int[] ChunkBytes;    // measured size of each bundle, for the GUI and the log
            public int BundleCount => ChunkStart.Length;
            public int TotalBytes { get { int t = 0; foreach (int b in ChunkBytes) t += b; return t; } }
            public Plan(Export[] exports, int[] chunkStart, int[] chunkBytes)
            { Exports = exports; ChunkStart = chunkStart; ChunkBytes = chunkBytes; }
        }

        volatile Plan _plan = Plan.Empty;

        int _resolvedEpoch = -1;
        int _resolveTickCounter = 0;
        volatile int _droppedOversize = 0;     // params whose single address would not fit a bundle (never, in practice)
        string _lastLoggedList = "";

        readonly IBuzzMachineHost host;

        Thread? _sender;
        volatile bool _running;
        readonly OscSender _osc = new OscSender();

        // MachineState restore is deferred to ImportFinished (graph not assembled at setter time).
        byte[]? _pendingLoad;

        public PedalOscDataMachine(IBuzzMachineHost host)
        {
            this.host = host;

            _running = true;
            _sender = new Thread(SenderLoop) { IsBackground = true, Name = "PedalOscDataSender" };
            _sender.Start();
        }

        // ==================================================================
        // AUDIO THREAD - unchanged from v1.3. Transport maths only: no allocation, no locks, no I/O,
        // no parameter enumeration.
        // ==================================================================
        public void Work()
        {
            float beatPhase = 0f, barPhase = 0f, bpm = 0f, playing = 0f;
            int beatsPerBar = BeatsPerBar < 1 ? 1 : BeatsPerBar;

            MasterInfo mi = host.MasterInfo;
            if (mi != null && mi.TicksPerBeat > 0 && mi.SamplesPerTick > 0)
            {
                bpm = mi.BeatsPerMin;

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
            _newest = next;
        }

        // ==================================================================
        // SENDER THREAD. Re-resolves on selection change (epoch) and periodically (~2s), polls cached
        // refs, builds the planned bundles, sends them back to back. All I/O here.
        // ==================================================================
        void SenderLoop()
        {
            int periodMs = Math.Max(1, 1000 / SendHz);
            var msgs = new List<(string, float)>(8 + 64);
            float[] values = Array.Empty<float>();   // one slot per export, grown on demand

            while (_running)
            {
                _osc.Retarget(OscEndpoint.Host(DstIp1, DstIp2, DstIp3, DstIp4),
                              OscEndpoint.Port(PortOffset));

                int epoch = _selectionEpoch;
                if (epoch != _resolvedEpoch || (++_resolveTickCounter * periodMs) >= 2000)
                {
                    _resolveTickCounter = 0;
                    ResolveSelection(epoch);
                }

                TransportFrame f = _slots[_newest];
                Plan plan = _plan;
                Export[] exports = plan.Exports;

                // Poll every export once per tick, before any bundle goes out, so the bundles of one
                // tick carry one consistent snapshot rather than values read microseconds apart.
                if (values.Length < exports.Length) values = new float[exports.Length];
                for (int i = 0; i < exports.Length; i++)
                {
                    float norm = 0f;
                    try
                    {
                        int raw = exports[i].Param.GetValue(exports[i].Track);   // hot: ConcurrentDictionary read
                        norm = (raw - exports[i].Min) / exports[i].Span;
                        if (norm < 0f) norm = 0f; else if (norm > 1f) norm = 1f;
                    }
                    catch { /* machine removed mid-poll; next resolve drops it */ }
                    values[i] = norm;
                }

                for (int c = 0; c < plan.BundleCount; c++)
                {
                    int from = plan.ChunkStart[c];
                    int to = c + 1 < plan.BundleCount ? plan.ChunkStart[c + 1] : exports.Length;

                    msgs.Clear();
                    msgs.Add((AddrVersion, SchemaVersion));
                    if (c == 0)
                    {
                        msgs.Add((SongPrefix + "beat", f.BeatPhase));
                        msgs.Add((SongPrefix + "bar", f.BarPhase));
                        msgs.Add((SongPrefix + "bpm", f.Bpm));
                        msgs.Add((SongPrefix + "playing", f.Playing));
                        msgs.Add((SongPrefix + "beatsperbar", f.BeatsPerBar));
                    }
                    for (int i = from; i < to; i++) msgs.Add((exports[i].Address, values[i]));

                    byte[] pkt = OscEncoder.EncodeBundle(msgs.ToArray());
                    _osc.Send(pkt, pkt.Length);
                }

                Thread.Sleep(periodMs);
            }
        }

        // ==================================================================
        // COLD PATH - sender thread only. Walks the selected machines' ParameterGroups (each
        // allocates), so it runs at ~0.5 Hz and caches. Resolves the name-keyed selection against the
        // live graph, builds addresses, and cuts the list into bundles that each fit SafeBundleBytes.
        // ==================================================================
        void ResolveSelection(int epoch)
        {
            _resolvedEpoch = epoch;

            try
            {
                ISong? song = host.Machine?.Graph?.Buzz?.Song;
                SelEntry[] sel = _selection;
                if (song == null || sel.Length == 0)
                {
                    _plan = new Plan(Array.Empty<Export>(), new[] { 0 }, new[] { MeasureBundle(Array.Empty<string>(), true) });
                    _droppedOversize = 0;
                    return;
                }

                var machines = song.Machines;              // allocates - cold path only

                // Index machines by name for O(1) lookup. Names are unique in Buzz.
                var byName = new Dictionary<string, IMachine>(machines.Count, StringComparer.Ordinal);
                for (int i = 0; i < machines.Count; i++) byName[machines[i].Name] = machines[i];

                var addrSeen = new HashSet<string>(StringComparer.Ordinal);
                var built = new List<Export>();

                foreach (SelEntry e in sel)
                {
                    if (!byName.TryGetValue(e.Machine, out IMachine? target) || target == null)
                        continue;                          // machine gone since save - skip

                    IParameterGroup? global = null;
                    foreach (var g in target.ParameterGroups)   // allocates - cold path only
                        if (g.Type == ParameterGroupType.Global) { global = g; break; }
                    if (global == null) continue;

                    string mName = Sanitise(target.Name);

                    // Resolve chosen params by name against this machine's global group.
                    var pByName = new Dictionary<string, IParameter>(StringComparer.Ordinal);
                    foreach (var p in global.Parameters)
                        if (!pByName.ContainsKey(p.Name)) pByName[p.Name] = p;

                    foreach (string pn in e.Params)
                    {
                        if (!pByName.TryGetValue(pn, out IParameter? p) || p == null) continue;
                        if (p.Type == ParameterType.Internal) continue;

                        float span = p.MaxValue - p.MinValue;
                        if (span <= 0f) continue;

                        string baseName = Sanitise(p.Name);
                        string name = baseName;
                        string addr = ParamPrefix + mName + "/" + name;
                        int suffix = 2;
                        while (!addrSeen.Add(addr))         // keep addresses globally unique
                        {
                            name = baseName + "_" + suffix++;
                            addr = ParamPrefix + mName + "/" + name;
                        }

                        built.Add(new Export { Param = p, Address = addr, Min = p.MinValue, Span = span });
                    }

                    // --- per-track parameters (Track group) ---
                    // One Export per (chosen track-param x track in the clamped range), each addressed
                    // /rebuzz/param/<machine>/<param>/<track>. The range is clamped to the LIVE
                    // TrackCount here, so the 2 s periodic resolve follows tracks as they are added or
                    // removed. GetValue(track) reads the same per-track ConcurrentDictionary the global
                    // read uses, so the hot path stays identical in cost and thread-safety.
                    if (e.TrackParams.Length > 0)
                    {
                        IParameterGroup? trackGroup = null;
                        foreach (var g in target.ParameterGroups)
                            if (g.Type == ParameterGroupType.Track) { trackGroup = g; break; }

                        if (trackGroup != null && trackGroup.TrackCount > 0)
                        {
                            int lo = e.TrackLo < 0 ? 0 : e.TrackLo;
                            int hi = e.TrackHi > trackGroup.TrackCount - 1 ? trackGroup.TrackCount - 1 : e.TrackHi;

                            if (hi >= lo)   // a reversed/empty range exports nothing rather than guessing
                            {
                                var tByName = new Dictionary<string, IParameter>(StringComparer.Ordinal);
                                foreach (var p in trackGroup.Parameters)
                                    if (!tByName.ContainsKey(p.Name)) tByName[p.Name] = p;

                                foreach (string pn in e.TrackParams)
                                {
                                    if (!tByName.TryGetValue(pn, out IParameter? p) || p == null) continue;
                                    if (p.Type == ParameterType.Internal) continue;

                                    float span = p.MaxValue - p.MinValue;
                                    if (span <= 0f) continue;

                                    string baseName = Sanitise(p.Name);
                                    for (int t = lo; t <= hi; t++)
                                    {
                                        string name = baseName + "/" + t;
                                        string addr = ParamPrefix + mName + "/" + name;
                                        int suffix = 2;
                                        while (!addrSeen.Add(addr))     // keep addresses globally unique
                                        {
                                            name = baseName + "_" + suffix++ + "/" + t;
                                            addr = ParamPrefix + mName + "/" + name;
                                        }

                                        built.Add(new Export { Param = p, Address = addr, Min = p.MinValue, Span = span, Track = t });
                                    }
                                }
                            }
                        }
                    }
                }

                // Cut the list into bundles. Nothing is trimmed any more: a parameter is dropped only
                // if its single address would not fit a bundle on its own, which no Buzz name reaches.
                var addrs = new List<string>(built.Count);
                foreach (var e in built) addrs.Add(e.Address);
                int[] chunkStart = PlanChunks(addrs, out int[] chunkBytes, out List<int> oversize);
                for (int i = oversize.Count - 1; i >= 0; i--) built.RemoveAt(oversize[i]);

                var plan = new Plan(built.ToArray(), chunkStart, chunkBytes);
                _plan = plan;
                _droppedOversize = oversize.Count;
                LogOnce(ref _lastLoggedList,
                    $"Pedal OSC Data - exporting {built.Count} params from {sel.Length} machine(s) in "
                    + $"{plan.BundleCount} bundle(s), {plan.TotalBytes} bytes per tick"
                    + (oversize.Count > 0 ? $" ({oversize.Count} dropped: address too long for one bundle)" : ""));
            }
            catch (Exception ex)
            {
                _plan = Plan.Empty;
                LogOnce(ref _lastLoggedList, "Pedal OSC Data - resolve failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Greedy, in selection order: bundle 0 opens with the version stamp and the song block,
        /// every later bundle with the version stamp alone; an address goes into the open bundle if
        /// the measured size stays within SafeBundleBytes, else it opens the next. Returns the first
        /// export index of each bundle; chunkBytes is each bundle's measured size. An address that
        /// would not fit even a fresh bundle on its own is reported in oversize (indices into addrs,
        /// ascending) and left out; the caller removes those exports so indices stay aligned. No
        /// Buzz name comes near that, but the case is closed rather than left to fragment. Sizes come
        /// from the canonical encoder through MeasureBundle, so the plan cannot drift from the bytes
        /// sent. Pure and static: the GUI calls it on an address list built without a graph walk.
        /// </summary>
        static int[] PlanChunks(IReadOnlyList<string> addrs, out int[] chunkBytes, out List<int> oversize)
        {
            var starts = new List<int> { 0 };
            var bytes = new List<int>();
            oversize = new List<int>();
            var cur = new List<string>();
            var alone = new List<string>(1) { "" };
            bool first = true;                          // the open bundle is bundle 0 (carries the song block)
            int kept = 0;                               // exports placed so far = the next export's index

            for (int i = 0; i < addrs.Count; i++)
            {
                cur.Add(addrs[i]);
                if (MeasureBundle(cur, first) <= SafeBundleBytes) { kept++; continue; }
                cur.RemoveAt(cur.Count - 1);

                alone[0] = addrs[i];
                if (MeasureBundle(alone, false) > SafeBundleBytes) { oversize.Add(i); continue; }

                // Close the open bundle and start the next one with this address. The open bundle is
                // never an empty tail bundle here: an address that fits a fresh bundle fits an empty
                // tail bundle, so it would have been placed above.
                bytes.Add(MeasureBundle(cur, first));
                starts.Add(kept);
                cur.Clear();
                first = false;
                cur.Add(addrs[i]);
                kept++;
            }
            bytes.Add(MeasureBundle(cur, first));

            chunkBytes = bytes.ToArray();
            return starts.ToArray();
        }

        // Exact bundle size via the canonical encoder (drift-proof): the version stamp, the song
        // block when withSong, then the given param addresses with dummy values. Cheap enough for
        // the 0.5 Hz resolve and for UI-rate metering.
        static int MeasureBundle(IReadOnlyList<string> paramAddrs, bool withSong)
        {
            var probe = new List<(string, float)>(6 + paramAddrs.Count) { (AddrVersion, SchemaVersion) };
            if (withSong)
            {
                probe.Add((SongPrefix + "beat", 0f));
                probe.Add((SongPrefix + "bar", 0f));
                probe.Add((SongPrefix + "bpm", 0f));
                probe.Add((SongPrefix + "playing", 0f));
                probe.Add((SongPrefix + "beatsperbar", 0f));
            }
            for (int i = 0; i < paramAddrs.Count; i++) probe.Add((paramAddrs[i], 0f));
            try { return OscEncoder.EncodeBundle(probe.ToArray()).Length; }
            catch { return 0; }
        }

        // ==================================================================
        // GUI-facing API. All called on the UI thread. Reads walk the live graph directly (the GUI is
        // not the audio thread, so cold walks are fine); writes rebuild the selection snapshot and
        // bump the epoch so the sender re-resolves.
        // ==================================================================

        public int MaxBundleBytesPublic => SafeBundleBytes;
        public int LastBundleCount => _plan.BundleCount;
        public int LastTotalBytes => _plan.TotalBytes;
        public int DroppedOversize => _droppedOversize;

        /// <summary>All machine names in song order, excluding this machine itself.</summary>
        public string[] GetSongMachineNames()
        {
            try
            {
                ISong? song = host.Machine?.Graph?.Buzz?.Song;
                string? self = host.Machine?.Name;
                if (song == null) return Array.Empty<string>();
                var ms = song.Machines;
                var list = new List<string>(ms.Count);
                foreach (var m in ms) if (m.Name != self) list.Add(m.Name);
                return list.ToArray();
            }
            catch { return Array.Empty<string>(); }
        }

        /// <summary>Exportable global parameter names of a machine (Internal / zero-span excluded).</summary>
        public string[] GetGlobalParamNames(string machineName)
        {
            try
            {
                ISong? song = host.Machine?.Graph?.Buzz?.Song;
                if (song == null) return Array.Empty<string>();
                foreach (var m in song.Machines)
                {
                    if (m.Name != machineName) continue;
                    foreach (var g in m.ParameterGroups)
                    {
                        if (g.Type != ParameterGroupType.Global) continue;
                        var list = new List<string>(g.Parameters.Count);
                        foreach (var p in g.Parameters)
                        {
                            if (p.Type == ParameterType.Internal) continue;
                            if (p.MaxValue - p.MinValue <= 0) continue;
                            list.Add(p.Name);
                        }
                        return list.ToArray();
                    }
                }
            }
            catch { }
            return Array.Empty<string>();
        }

        /// <summary>Live track count of a machine's Track group (0 if it has none).</summary>
        public int GetTrackCount(string machineName)
        {
            try
            {
                ISong? song = host.Machine?.Graph?.Buzz?.Song;
                if (song == null) return 0;
                foreach (var m in song.Machines)
                {
                    if (m.Name != machineName) continue;
                    foreach (var g in m.ParameterGroups)
                        if (g.Type == ParameterGroupType.Track) return g.TrackCount;
                    return 0;
                }
            }
            catch { }
            return 0;
        }

        /// <summary>Exportable track-group parameter names of a machine (Internal / zero-span excluded).</summary>
        public string[] GetTrackParamNames(string machineName)
        {
            try
            {
                ISong? song = host.Machine?.Graph?.Buzz?.Song;
                if (song == null) return Array.Empty<string>();
                foreach (var m in song.Machines)
                {
                    if (m.Name != machineName) continue;
                    foreach (var g in m.ParameterGroups)
                    {
                        if (g.Type != ParameterGroupType.Track) continue;
                        var list = new List<string>(g.Parameters.Count);
                        foreach (var p in g.Parameters)
                        {
                            if (p.Type == ParameterType.Internal) continue;
                            if (p.MaxValue - p.MinValue <= 0) continue;
                            list.Add(p.Name);
                        }
                        return list.ToArray();
                    }
                }
            }
            catch { }
            return Array.Empty<string>();
        }

        public bool IsTrackParamSelected(string machineName, string paramName)
        {
            foreach (var e in _selection)
                if (e.Machine == machineName)
                    foreach (var p in e.TrackParams) if (p == paramName) return true;
            return false;
        }

        /// <summary>The chosen track range for a machine, clamped to [0, trackCount-1]. Defaults to
        /// track 0 only when the machine is not yet selected.</summary>
        public void GetTrackRange(string machineName, out int lo, out int hi)
        {
            lo = 0; hi = 0;
            foreach (var e in _selection)
                if (e.Machine == machineName) { lo = e.TrackLo; hi = e.TrackHi; break; }
            int tc = GetTrackCount(machineName);
            int max = tc > 0 ? tc - 1 : 0;
            if (lo < 0) lo = 0; if (lo > max) lo = max;
            if (hi < lo) hi = lo; if (hi > max) hi = max;
        }

        public bool IsMachineIncluded(string machineName)
        {
            foreach (var e in _selection) if (e.Machine == machineName) return true;
            return false;
        }

        public int SelectedMachineCount => _selection.Length;

        public int SelectedParamCount
        {
            get { int n = 0; foreach (var e in _selection) n += e.Params.Length; return n; }
        }

        /// <summary>Total OSC addresses the current selection emits: global params plus one per
        /// (track param x track in range) per machine. This is what the receiver sees and what the
        /// byte meter reflects.</summary>
        public int SelectedAddressCount
        {
            get
            {
                int n = 0;
                foreach (var e in _selection)
                {
                    n += e.Params.Length;
                    if (e.TrackParams.Length > 0 && e.TrackHi >= e.TrackLo)
                        n += e.TrackParams.Length * (e.TrackHi - e.TrackLo + 1);
                }
                return n;
            }
        }

        /// <summary>Addresses emitted for one machine (global + track instances), for the list badge.</summary>
        public int GetSelectedAddressCount(string machineName)
        {
            foreach (var e in _selection)
                if (e.Machine == machineName)
                {
                    int n = e.Params.Length;
                    if (e.TrackParams.Length > 0 && e.TrackHi >= e.TrackLo)
                        n += e.TrackParams.Length * (e.TrackHi - e.TrackLo + 1);
                    return n;
                }
            return 0;
        }

        public string[] GetSelectedParams(string machineName)
        {
            foreach (var e in _selection)
                if (e.Machine == machineName) return (string[])e.Params.Clone();
            return Array.Empty<string>();
        }

        public bool IsParamSelected(string machineName, string paramName)
        {
            foreach (var e in _selection)
                if (e.Machine == machineName)
                    foreach (var p in e.Params) if (p == paramName) return true;
            return false;
        }

        /// <summary>Plan the CURRENT selection (address math only, no graph walk) so the meter can
        /// update live as boxes are ticked, before the next resolve. Returns the total bytes per tick;
        /// bundles is how many packets that is, lastBundleBytes how full the final one is.</summary>
        public int EstimatePlan(out int bundles, out int lastBundleBytes)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var addrs = new List<string>();
            foreach (var e in _selection)
            {
                string mName = Sanitise(e.Machine);
                foreach (var pn in e.Params)
                {
                    string baseName = Sanitise(pn);
                    string name = baseName, addr = ParamPrefix + mName + "/" + name;
                    int suffix = 2;
                    while (!seen.Add(addr)) { name = baseName + "_" + suffix++; addr = ParamPrefix + mName + "/" + name; }
                    addrs.Add(addr);
                }

                // Track params multiply by the chosen range. No graph here, so the stored range is
                // used as-is; resolve clamps to live TrackCount, so this can over-count slightly if a
                // song's track count later shrinks, which only makes the meter conservative.
                if (e.TrackParams.Length > 0 && e.TrackHi >= e.TrackLo)
                {
                    foreach (var pn in e.TrackParams)
                    {
                        string baseName = Sanitise(pn);
                        for (int t = e.TrackLo; t <= e.TrackHi; t++)
                        {
                            string name = baseName + "/" + t, addr = ParamPrefix + mName + "/" + name;
                            int suffix = 2;
                            while (!seen.Add(addr)) { name = baseName + "_" + suffix++ + "/" + t; addr = ParamPrefix + mName + "/" + name; }
                            addrs.Add(addr);
                        }
                    }
                }
            }
            PlanChunks(addrs, out int[] chunkBytes, out _);
            bundles = chunkBytes.Length;
            lastBundleBytes = chunkBytes[chunkBytes.Length - 1];
            int total = 0;
            foreach (int b in chunkBytes) total += b;
            return total;
        }

        public void SetMachineIncluded(string machineName, bool included)
        {
            var cur = new List<SelEntry>(_selection);
            int idx = cur.FindIndex(e => e.Machine == machineName);
            if (included && idx < 0)
            {
                cur.Add(new SelEntry { Machine = machineName, Params = Array.Empty<string>() });
            }
            else if (!included && idx >= 0)
            {
                cur.RemoveAt(idx);
            }
            else return;
            Publish(cur);
        }

        public void SetParamSelected(string machineName, string paramName, bool selected)
        {
            var cur = new List<SelEntry>(_selection);
            int idx = cur.FindIndex(e => e.Machine == machineName);
            if (idx < 0)
            {
                if (!selected) return;
                cur.Add(new SelEntry { Machine = machineName, Params = new[] { paramName } });
                Publish(cur);
                return;
            }

            var ps = new List<string>(cur[idx].Params);
            bool has = ps.Contains(paramName);
            if (selected && !has) ps.Add(paramName);
            else if (!selected && has) ps.Remove(paramName);
            else return;
            var prev = cur[idx];
            cur[idx] = new SelEntry { Machine = machineName, Params = ps.ToArray(),
                                      TrackParams = prev.TrackParams, TrackLo = prev.TrackLo, TrackHi = prev.TrackHi };
            Publish(cur);
        }

        public void SetAllParams(string machineName, bool selected)
        {
            var cur = new List<SelEntry>(_selection);
            int idx = cur.FindIndex(e => e.Machine == machineName);
            if (!selected)
            {
                if (idx < 0) return;
                var p0 = cur[idx];
                cur[idx] = new SelEntry { Machine = machineName, Params = Array.Empty<string>(),
                                          TrackParams = p0.TrackParams, TrackLo = p0.TrackLo, TrackHi = p0.TrackHi };
                Publish(cur);
                return;
            }
            string[] all = GetGlobalParamNames(machineName);
            if (idx < 0)
            {
                cur.Add(new SelEntry { Machine = machineName, Params = all });
            }
            else
            {
                var p0 = cur[idx];
                cur[idx] = new SelEntry { Machine = machineName, Params = all,
                                          TrackParams = p0.TrackParams, TrackLo = p0.TrackLo, TrackHi = p0.TrackHi };
            }
            Publish(cur);
        }

        // ── track-param mutators (mirror the global ones, preserving the global selection) ──
        public void SetTrackParamSelected(string machineName, string paramName, bool selected)
        {
            var cur = new List<SelEntry>(_selection);
            int idx = cur.FindIndex(e => e.Machine == machineName);
            if (idx < 0)
            {
                if (!selected) return;
                cur.Add(new SelEntry { Machine = machineName, TrackParams = new[] { paramName } });
                Publish(cur);
                return;
            }
            var prev = cur[idx];
            var ps = new List<string>(prev.TrackParams);
            bool has = ps.Contains(paramName);
            if (selected && !has) ps.Add(paramName);
            else if (!selected && has) ps.Remove(paramName);
            else return;
            cur[idx] = new SelEntry { Machine = machineName, Params = prev.Params,
                                      TrackParams = ps.ToArray(), TrackLo = prev.TrackLo, TrackHi = prev.TrackHi };
            Publish(cur);
        }

        public void SetAllTrackParams(string machineName, bool selected)
        {
            var cur = new List<SelEntry>(_selection);
            int idx = cur.FindIndex(e => e.Machine == machineName);
            string[] all = selected ? GetTrackParamNames(machineName) : Array.Empty<string>();
            if (idx < 0)
            {
                if (!selected) return;
                cur.Add(new SelEntry { Machine = machineName, TrackParams = all });
            }
            else
            {
                var prev = cur[idx];
                cur[idx] = new SelEntry { Machine = machineName, Params = prev.Params,
                                          TrackParams = all, TrackLo = prev.TrackLo, TrackHi = prev.TrackHi };
            }
            Publish(cur);
        }

        /// <summary>Set the inclusive track range for a machine, clamped to [0, trackCount-1] with
        /// lo &lt;= hi. Creates the machine entry if needed so the range can be set before any track
        /// param is ticked.</summary>
        public void SetTrackRange(string machineName, int lo, int hi)
        {
            int tc = GetTrackCount(machineName);
            int max = tc > 0 ? tc - 1 : 0;
            if (lo < 0) lo = 0; if (lo > max) lo = max;
            if (hi < lo) hi = lo; if (hi > max) hi = max;

            var cur = new List<SelEntry>(_selection);
            int idx = cur.FindIndex(e => e.Machine == machineName);
            if (idx < 0)
            {
                if (lo == 0 && hi == 0) return;   // default range on an unselected machine: store nothing
                cur.Add(new SelEntry { Machine = machineName, TrackLo = lo, TrackHi = hi });
            }
            else
            {
                var prev = cur[idx];
                if (prev.TrackLo == lo && prev.TrackHi == hi) return;
                cur[idx] = new SelEntry { Machine = machineName, Params = prev.Params,
                                          TrackParams = prev.TrackParams, TrackLo = lo, TrackHi = hi };
            }
            Publish(cur);
        }

        void Publish(List<SelEntry> next)
        {
            _selection = next.ToArray();
            _selectionEpoch++;
        }

        // ==================================================================
        // Persistence. MachineState is XML-serialized by ReBuzz; we hand-roll a versioned byte[] into
        // it (Patcher pattern). Restore is deferred to ImportFinished so the graph exists and machine
        // names resolve; the name map reconciles load-time renames.
        // ==================================================================
        public class StateData
        {
            // v1: machine + global param names. v2: adds, per entry, track param names and the
            // inclusive track range. v1 songs load fine (track fields default empty / track 0).
            public const byte CurrentVersion = 2;
            public byte Version = CurrentVersion;
            public byte[]? Data;
        }

        public StateData MachineState
        {
            get
            {
                using var ms = new MemoryStream();
                using var w = new BinaryWriter(ms);
                w.Write(StateData.CurrentVersion);
                SelEntry[] sel = _selection;
                w.Write(sel.Length);
                foreach (var e in sel)
                {
                    w.Write(e.Machine ?? "");
                    w.Write(e.Params.Length);
                    foreach (var p in e.Params) w.Write(p ?? "");
                    // v2: track-group params and the inclusive track range.
                    w.Write(e.TrackParams.Length);
                    foreach (var p in e.TrackParams) w.Write(p ?? "");
                    w.Write(e.TrackLo);
                    w.Write(e.TrackHi);
                }
                return new StateData { Data = ms.ToArray() };
            }
            set { _pendingLoad = value?.Data; }
        }

        public void ImportFinished(IDictionary<string, string> machineNameMap)
        {
            if (_pendingLoad == null) return;
            try
            {
                using var ms = new MemoryStream(_pendingLoad);
                using var r = new BinaryReader(ms);
                byte version = r.ReadByte();
                int mc = r.ReadInt32();
                var list = new List<SelEntry>(mc);
                for (int i = 0; i < mc; i++)
                {
                    string mn = r.ReadString();
                    if (machineNameMap != null && machineNameMap.TryGetValue(mn, out string? mapped) && mapped != null)
                        mn = mapped;                       // reconcile a load-time rename
                    int pc = r.ReadInt32();
                    var ps = new string[pc];
                    for (int p = 0; p < pc; p++) ps[p] = r.ReadString();

                    string[] tps = Array.Empty<string>();
                    int tlo = 0, thi = 0;
                    if (version >= 2)
                    {
                        int tc = r.ReadInt32();
                        tps = new string[tc];
                        for (int p = 0; p < tc; p++) tps[p] = r.ReadString();
                        tlo = r.ReadInt32();
                        thi = r.ReadInt32();
                    }
                    list.Add(new SelEntry { Machine = mn, Params = ps, TrackParams = tps, TrackLo = tlo, TrackHi = thi });
                }
                _selection = list.ToArray();
                _selectionEpoch++;                          // trigger a resolve on the sender thread
            }
            catch (Exception ex)
            {
                LogOnce(ref _lastLoggedList, "Pedal OSC Data - load failed: " + ex.Message);
            }
            finally { _pendingLoad = null; }
        }

        // ==================================================================
        // Helpers.
        // ==================================================================
        void LogOnce(ref string last, string line)
        {
            try
            {
                if (line == last) return;
                last = line;
                host.Machine?.Graph?.Buzz?.DCWriteLine(line);
            }
            catch { }
        }

        /// <summary>Fold a string to a valid OSC address element: [a-z0-9_], everything else '_'.</summary>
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

        public void Dispose()
        {
            _running = false;
            try { _sender?.Join(200); } catch { }
            _osc.Dispose();
            _plan = Plan.Empty;
        }
    }
}
