using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BuzzGUI.Interfaces;

namespace WDE.PedalOscData
{
    /// <summary>
    /// Settings window for Pedal OSC Data. Master (machines in song) / detail (that machine's global
    /// params) with per-parameter checkboxes and a live, measured meter of how many bundles the
    /// selection takes per tick and how full the last one is. Lists are built in code (dynamic
    /// counts) - the Patcher idiom. The machine is the single source of truth for the selection; this
    /// control only reads it and calls its mutators. Since v2.1 nothing is refused here: a selection
    /// that outgrows one packet simply takes two.
    /// </summary>
    public partial class GUI : UserControl, IMachineGUI
    {
        static readonly SolidColorBrush RowSelBrush = new(Color.FromRgb(0x1E, 0x3A, 0x5F));
        static readonly SolidColorBrush TextBrush   = new(Color.FromRgb(0xE0, 0xE0, 0xE0));
        static readonly SolidColorBrush MutedBrush  = new(Color.FromRgb(0x9A, 0xA0, 0xA6));
        static readonly SolidColorBrush GreenBrush  = new(Color.FromRgb(0x1D, 0x9E, 0x75));
        static readonly SolidColorBrush AmberBrush  = new(Color.FromRgb(0xEF, 0x9F, 0x27));
        static readonly SolidColorBrush RedBrush    = new(Color.FromRgb(0xE2, 0x4B, 0x4A));

        static readonly SolidColorBrush HeadBrush = new(Color.FromRgb(0x22, 0x22, 0x22));
        static readonly SolidColorBrush LineBrush = new(Color.FromRgb(0x7F, 0xB8, 0xFF));

        PedalOscDataMachine? machine;
        string? selectedMachine;
        bool building;   // guards checkbox events fired while we repopulate
        TextBox? trackLoBox, trackHiBox;   // the range editor's two fields, for in-place re-clamp

        public GUI() { InitializeComponent(); }

        // ── IMachineGUI ───────────────────────────────────────────────────────
        IMachine? _iMachine;
        public IMachine Machine
        {
            get => _iMachine!;
            set
            {
                _iMachine = value;
                machine   = value?.ManagedMachine as PedalOscDataMachine;
                if (machine == null) return;

                BuildMachineList();
                if (selectedMachine == null)
                {
                    var names = machine.GetSongMachineNames();
                    if (names.Length > 0) selectedMachine = names[0];
                }
                BuildParamList();
                RefreshMeter();
                RefreshSummary();
                RefreshDest();
            }
        }

        // ── Master: machines in song ──────────────────────────────────────────
        void BuildMachineList()
        {
            building = true;
            MachineList.Children.Clear();
            foreach (string name in machine.GetSongMachineNames())
            {
                var row = new DockPanel { Margin = new Thickness(0), LastChildFill = true };
                if (name == selectedMachine) row.Background = RowSelBrush;

                var cb = new CheckBox
                {
                    IsChecked = machine.IsMachineIncluded(name),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 3, 6, 3),
                    Tag = name
                };
                cb.Checked   += MachineCheck_Changed;
                cb.Unchecked += MachineCheck_Changed;
                DockPanel.SetDock(cb, Dock.Left);

                int pc = machine.GetSelectedAddressCount(name);
                var count = new TextBlock
                {
                    Text = pc > 0 ? pc.ToString() : "",
                    Foreground = MutedBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                };
                DockPanel.SetDock(count, Dock.Right);

                var label = new TextBlock
                {
                    Text = name,
                    Foreground = TextBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                label.MouseLeftButtonUp += (_, __) => { selectedMachine = name; BuildMachineList(); BuildParamList(); };

                row.Children.Add(cb);
                row.Children.Add(count);
                row.Children.Add(label);
                MachineList.Children.Add(row);
            }
            building = false;
        }

        void MachineCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (building || machine == null) return;
            var cb = (CheckBox)sender;
            string name = (string)cb.Tag;
            machine.SetMachineIncluded(name, cb.IsChecked == true);
            selectedMachine = name;
            BuildMachineList();
            BuildParamList();
            RefreshMeter();
            RefreshSummary();
        }

        // ── Detail: selected machine's params ─────────────────────────────────
        void BuildParamList()
        {
            building = true;
            ParamList.Children.Clear();
            trackLoBox = trackHiBox = null;
            ParamHeader.Text = selectedMachine ?? "Parameters";
            if (machine == null || selectedMachine == null) { building = false; return; }

            string filter = (Search.Text ?? "").Trim().ToLowerInvariant();

            int trackCount = machine.GetTrackCount(selectedMachine);
            string[] trackParams = trackCount > 0 ? machine.GetTrackParamNames(selectedMachine) : Array.Empty<string>();
            bool hasTrack = trackParams.Length > 0;

            // When a machine has both groups, label them so the two blocks don't read as one flat list.
            if (hasTrack) ParamList.Children.Add(MakeSectionHeader("Global parameters", null, null));

            foreach (string p in machine.GetGlobalParamNames(selectedMachine))
            {
                if (filter.Length > 0 && !p.ToLowerInvariant().Contains(filter)) continue;
                var cb = new CheckBox
                {
                    Content = p,
                    Foreground = TextBrush,
                    IsChecked = machine.IsParamSelected(selectedMachine, p),
                    Margin = new Thickness(6, 3, 6, 3),
                    Tag = p
                };
                cb.Checked   += ParamCheck_Changed;
                cb.Unchecked += ParamCheck_Changed;
                ParamList.Children.Add(cb);
            }

            if (hasTrack)
            {
                ParamList.Children.Add(MakeSectionHeader(
                    $"Track parameters — {trackCount} track{(trackCount == 1 ? "" : "s")}",
                    onAll:  () => { machine.SetAllTrackParams(selectedMachine!, true);  BuildMachineList(); BuildParamList(); RefreshMeter(); RefreshSummary(); },
                    onNone: () => { machine.SetAllTrackParams(selectedMachine!, false); BuildMachineList(); BuildParamList(); RefreshMeter(); RefreshSummary(); }));

                ParamList.Children.Add(MakeRangeRow(trackCount));

                foreach (string p in trackParams)
                {
                    if (filter.Length > 0 && !p.ToLowerInvariant().Contains(filter)) continue;
                    var cb = new CheckBox
                    {
                        Content = p,
                        Foreground = TextBrush,
                        IsChecked = machine.IsTrackParamSelected(selectedMachine, p),
                        Margin = new Thickness(6, 3, 6, 3),
                        Tag = p
                    };
                    cb.Checked   += TrackParamCheck_Changed;
                    cb.Unchecked += TrackParamCheck_Changed;
                    ParamList.Children.Add(cb);
                }
            }

            building = false;
        }

        void ParamCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (building || machine == null || selectedMachine == null) return;
            var cb = (CheckBox)sender;
            machine.SetParamSelected(selectedMachine, (string)cb.Tag, cb.IsChecked == true);
            BuildMachineList();
            RefreshMeter();
            RefreshSummary();
        }

        void TrackParamCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (building || machine == null || selectedMachine == null) return;
            var cb = (CheckBox)sender;
            machine.SetTrackParamSelected(selectedMachine, (string)cb.Tag, cb.IsChecked == true);
            BuildMachineList();
            RefreshMeter();
            RefreshSummary();
        }

        // A section divider with a title and, optionally, All/None buttons for that section.
        FrameworkElement MakeSectionHeader(string text, Action? onAll, Action? onNone)
        {
            var dp = new DockPanel { Background = HeadBrush, Margin = new Thickness(0, 6, 0, 2), LastChildFill = true };
            if (onNone != null)
            {
                var none = MakeToolButton("None"); none.Click += (_, __) => onNone();
                DockPanel.SetDock(none, Dock.Right); dp.Children.Add(none);
            }
            if (onAll != null)
            {
                var all = MakeToolButton("All"); all.Click += (_, __) => onAll();
                DockPanel.SetDock(all, Dock.Right); dp.Children.Add(all);
            }
            dp.Children.Add(new TextBlock
            {
                Text = text, Foreground = MutedBrush, Padding = new Thickness(6, 3, 6, 3),
                VerticalAlignment = VerticalAlignment.Center
            });
            return dp;
        }

        // The track-range editor: "Export tracks [lo] to [hi]   (0–N-1)". Commits on Enter or focus
        // loss; the machine clamps lo/hi to the live track count and lo<=hi, and we echo the clamped
        // values back into the boxes in place (no list rebuild, so focus and scroll survive).
        FrameworkElement MakeRangeRow(int trackCount)
        {
            machine!.GetTrackRange(selectedMachine!, out int lo, out int hi);

            var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 2, 6, 4) };
            panel.Children.Add(new TextBlock { Text = "Export tracks", Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center });

            trackLoBox = MakeNumBox(lo);
            trackLoBox.Margin = new Thickness(8, 0, 0, 0);
            trackHiBox = MakeNumBox(hi);

            panel.Children.Add(trackLoBox);
            panel.Children.Add(new TextBlock { Text = "to", Foreground = MutedBrush, Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(trackHiBox);
            panel.Children.Add(new TextBlock { Text = $"(0–{Math.Max(0, trackCount - 1)})", Foreground = MutedBrush, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            return panel;
        }

        TextBox MakeNumBox(int value)
        {
            var tb = new TextBox
            {
                Text = value.ToString(),
                Width = 40,
                Height = 22,
                Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2A)),
                Foreground = TextBrush,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x48, 0x48, 0x48)),
                VerticalContentAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            tb.LostFocus += (_, __) => CommitTrackRange();
            tb.KeyDown += (_, ev) => { if (ev.Key == Key.Enter) { CommitTrackRange(); ev.Handled = true; } };
            return tb;
        }

        Button MakeToolButton(string text)
        {
            var b = new Button { Content = text, Margin = new Thickness(2, 2, 6, 2), Padding = new Thickness(8, 1, 8, 1), Height = 20, Cursor = System.Windows.Input.Cursors.Hand };
            if (TryFindResource("ToolButtonStyle") is Style s) b.Style = s;
            return b;
        }

        void CommitTrackRange()
        {
            if (building || machine == null || selectedMachine == null || trackLoBox == null || trackHiBox == null) return;
            int lo = ParseInt(trackLoBox.Text, 0);
            int hi = ParseInt(trackHiBox.Text, 0);
            machine.SetTrackRange(selectedMachine, lo, hi);

            machine.GetTrackRange(selectedMachine, out int clo, out int chi);
            building = true;
            trackLoBox.Text = clo.ToString();
            trackHiBox.Text = chi.ToString();
            building = false;

            BuildMachineList();
            RefreshMeter();
            RefreshSummary();
        }

        static int ParseInt(string? s, int fallback) => int.TryParse((s ?? "").Trim(), out int v) ? v : fallback;

        void BtnAll_Click(object sender, RoutedEventArgs e)
        {
            if (machine == null || selectedMachine == null) return;
            machine.SetAllParams(selectedMachine, true);
            BuildMachineList(); BuildParamList(); RefreshMeter(); RefreshSummary();
        }

        void BtnNone_Click(object sender, RoutedEventArgs e)
        {
            if (machine == null || selectedMachine == null) return;
            machine.SetAllParams(selectedMachine, false);
            BuildMachineList(); BuildParamList(); RefreshMeter(); RefreshSummary();
        }

        void Search_TextChanged(object sender, TextChangedEventArgs e) => BuildParamList();

        // ── Meter / summary / destination ─────────────────────────────────────
        // The bar shows how full the LAST bundle is, so it fills towards the frame limit and drops
        // back as a new bundle opens; the text carries the totals. Colour follows the packet count:
        // one bundle green, two to four amber, five or more red (that is 625+ packets a second from
        // this one machine - fine on loopback, worth noticing on a LAN).
        void RefreshMeter()
        {
            if (machine == null) return;
            int total = machine.EstimatePlan(out int bundles, out int last);
            int max   = machine.MaxBundleBytesPublic;
            double frac = max > 0 ? Math.Min(1.0, (double)last / max) : 0;

            MeterText.Text = bundles == 1
                ? $"{total} / {max} bytes · 1 bundle · {machine.SelectedAddressCount} values"
                : $"{total} bytes · {bundles} bundles ({last} / {max} in the last) · {machine.SelectedAddressCount} values";
            MeterFill.SetFillWidthLater(this, frac);
            var brush = bundles >= 5 ? RedBrush : (bundles >= 2 ? AmberBrush : GreenBrush);
            MeterFill.Fill = brush;
            MeterText.Foreground = bundles >= 2 ? brush : MutedBrush;
        }

        void RefreshSummary()
        {
            if (machine == null) return;
            Summary.Text = $"{machine.SelectedMachineCount} machines · {machine.SelectedAddressCount} values";
        }

        void RefreshDest()
        {
            // Destination lives in parameters (Dst IP 1-4, Port +) edited from the rack; show it read-only.
            DestText.Text = "Destination: set Dst IP 1–4 and Port + in the parameter rack · saves with the song";
        }
    }

    // The meter fill width depends on the container width, which is not known until layout. This tiny
    // extension defers the width set to the next render tick so the bar sizes correctly on first show
    // and on resize without a Grid/ActualWidth binding.
    static class MeterExt
    {
        public static void SetFillWidthLater(this System.Windows.Shapes.Rectangle rect, FrameworkElement host, double frac)
        {
            host.Dispatcher.BeginInvoke(new Action(() =>
            {
                var parent = rect.Parent as FrameworkElement;
                double w = parent?.ActualWidth ?? 0;
                rect.Width = Math.Max(0, w * frac);
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }
}
