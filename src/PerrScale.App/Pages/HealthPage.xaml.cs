using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using System.Windows.Threading;
using PerrScale.Core.Monitoring;
using PerrScale.Core.Signaling;

namespace PerrScale.App.Pages;

/// <summary>Allumé ou éteint, depuis quand, autonomie et historique des arrêts de chaque ordinateur.</summary>
public partial class HealthPage : UserControl, IDisposable
{
    private const int MaxStops = 12;
    private readonly AppCore _core;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly Dictionary<string, Machine> _machines = [];
    private readonly bool _ready;

    public HealthPage(AppCore core)
    {
        _core = core;
        InitializeComponent();
        _ready = true;
        core.Changed += Refresh;
        core.Health.Changed += Refresh;
        _timer.Tick += (_, _) => core.Health.Refresh();
        _timer.Start();
        core.Health.Refresh();
        Refresh();
    }

    private int Days => int.Parse((string)((ComboBoxItem)Period.SelectedItem).Tag);
    private void OnPeriod(object sender, SelectionChangedEventArgs e) { if (_ready) Refresh(); }

    private void Refresh()
    {
        Show("", "cet ordinateur", _core.Health.Local, PresenceState.Online, true);
        foreach (var c in _core.Settings.Computers.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)) Show(c.Id, c.Name, _core.Health.Of(c.Id), _core.PresenceOf(c.Id), false);
        foreach (var gone in _machines.Keys.Where(k => k.Length > 0 && _core.Settings.Computers.All(c => c.Id != k)).ToArray()) { Machines.Children.Remove(_machines[gone].Section); _machines.Remove(gone); }
    }

    private void Show(string id, string name, HealthReport? report, PresenceState? presence, bool local)
    {
        if (!_machines.TryGetValue(id, out var machine)) { _machines[id] = machine = new Machine(this); Machines.Children.Add(machine.Section); }
        machine.Section.Header = name;
        Deco.SetIcon(machine.Section, Ui.Icon(presence));
        machine.Update(report, presence, local, Days);
    }

    public void Dispose()
    {
        _timer.Stop();
        _core.Changed -= Refresh;
        _core.Health.Changed -= Refresh;
    }

    /// <summary>Bloc d'un ordinateur, mis à jour sur place pour ne pas faire clignoter la page.</summary>
    private sealed class Machine
    {
        private readonly HealthPage _page;
        private readonly StackPanel _body = new();
        private readonly TightText _state = new() { Size = 40, Tracking = -0.03, Fit = true, HorizontalAlignment = HorizontalAlignment.Left };
        private readonly TextBlock _since;
        private readonly WrapPanel _figures = new() { Margin = new Thickness(0, 16, 0, 4) };
        private readonly UptimeStrip _strip = new() { Margin = new Thickness(0, 12, 0, 0) };
        private readonly TextBlock _summary;
        private readonly StackPanel _stops = new() { Margin = new Thickness(0, 12, 0, 0) };
        public HeaderedContentControl Section { get; }

        public Machine(HealthPage page)
        {
            _page = page;
            _since = Note(14, new Thickness(0, 4, 0, 0));
            _summary = Note(14, new Thickness(0, 14, 0, 0));
            foreach (var c in new UIElement[] { _state, _since, _figures, _strip, _summary, _stops }) _body.Children.Add(c);
            Section = new HeaderedContentControl { Style = (Style)page.FindResource("Section"), Content = _body };
        }

        private TextBlock Note(double size, Thickness margin, string text = "") => new() { Style = (Style)_page.FindResource("Note"), FontSize = size, Margin = margin, Text = text };
        private static Visibility Visible(bool v) => v ? Visibility.Visible : Visibility.Collapsed;

        public void Update(HealthReport? r, PresenceState? presence, bool local, int days)
        {
            var on = presence is PresenceState.Online or PresenceState.Locked;
            _state.Text = presence switch
            {
                PresenceState.Online => "en marche",
                PresenceState.Locked => "en marche, verrouillé",
                PresenceState.Sleeping => "en veille",
                PresenceState.Offline => "éteint ou injoignable",
                _ => "état inconnu"
            };
            _figures.Visibility = _strip.Visibility = _summary.Visibility = _stops.Visibility = Visible(r is not null);
            if (r is null)
            {
                _since.Text = local ? "Lecture du journal de Windows…" : "Ouvrez une session vers cet ordinateur une première fois : son historique sera relevé à ce moment-là.";
                return;
            }

            var age = DateTimeOffset.UtcNow - r.Time;
            _since.Text = on ? $"Démarré depuis {UptimeStrip.Length(DateTimeOffset.UtcNow - r.BootTime)}, le {r.BootTime.LocalDateTime.ToString("d MMMM à HH:mm", CultureInfo.GetCultureInfo("fr-FR"))}" : "« Injoignable » peut aussi vouloir dire que PerrScale n'y est pas ouvert ou que le réseau est coupé.";
            if (!local && age > TimeSpan.FromMinutes(2)) _since.Text += $"\nRelevé {Ui.Ago(r.Time)}. Ouvrez une session pour l'actualiser.";

            _figures.Children.Clear();
            Figure("autonomie", r.Battery is not { } b ? "sur secteur" : $"{b.Percent} %", r.Battery is not { } c ? "pas de batterie" : c.PluggedIn ? "branché" : c.Remaining is { } left ? $"{UptimeStrip.Length(left)} restantes" : "sur batterie");
            Figure("processeur", $"{r.CpuPercent} %", "utilisé");
            Figure("mémoire", $"{100 * r.MemoryUsed / Math.Max(1, r.MemoryTotal)} %", $"{Ui.Size(r.MemoryUsed)} sur {Ui.Size(r.MemoryTotal)}");
            foreach (var d in r.Disks.Take(4)) Figure($"disque {d.Name}", $"{Ui.Size(d.Free)}", $"libres sur {Ui.Size(d.Total)}");

            var start = new DateTimeOffset(DateTime.Today.AddDays(1 - days));
            var spans = Uptime.Timeline(r.Events, r.HistoryFrom > start ? r.HistoryFrom : start, local ? DateTimeOffset.UtcNow : r.Time);
            _strip.Show(spans, days);
            var s = Uptime.Summarize(spans);
            _summary.Text = $"Allumé {(s.OnShare is > 0.99 and < 1 ? Math.Min(s.OnShare, 0.999).ToString("P1") : s.OnShare.ToString("P0"))} du temps · {Count(s.Stops, "arrêt ou redémarrage", "arrêts ou redémarrages")}, dont {Count(s.Unexpected, "coupure brutale", "coupures brutales")} · {Count(s.Sleeps, "mise en veille", "mises en veille")} · plus longue période sans arrêt : {UptimeStrip.Length(s.LongestRun)}";

            _stops.Children.Clear();
            var stops = spans.Where(x => x.State == MachineState.Off).Reverse().ToArray();
            foreach (var stop in stops.Take(MaxStops)) Stop(stop);
            if (stops.Length > MaxStops) _stops.Children.Add(Note(13, new Thickness(0, 6, 0, 0), $"et {stops.Length - MaxStops} plus anciens, visibles sur la frise"));
        }

        private static string Count(int n, string one, string many) => n switch { 0 => $"aucun{(one.StartsWith("arrêt") ? "" : "e")} {one}", 1 => $"1 {one}", _ => $"{n} {many}" };

        private void Figure(string label, string value, string detail)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 0, 34, 14), MinWidth = 96 };
            panel.Children.Add(Note(12.5, default, label));
            panel.Children.Add(new TextBlock { Text = value, FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 3, 0, 2), TextWrapping = TextWrapping.NoWrap });
            panel.Children.Add(Note(12.5, default, detail));
            _figures.Children.Add(panel);
        }

        private void Stop(StateSpan s)
        {
            var row = new Grid { Margin = new Thickness(0, 5, 0, 0) };
            foreach (var width in new[] { new GridLength(16), new GridLength(170), new GridLength(130), new GridLength(1, GridUnitType.Star) }) row.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            if (s.Unexpected)
            {
                var mark = new Rectangle { Width = 7, Height = 7, HorizontalAlignment = HorizontalAlignment.Left };
                mark.SetResourceReference(Shape.FillProperty, "Bad");
                row.Children.Add(mark);
            }
            string[] cells = [s.From.LocalDateTime.ToString("ddd d MMM, HH:mm", CultureInfo.GetCultureInfo("fr-FR")), s.Length < TimeSpan.FromSeconds(1) ? "redémarrage" : $"arrêté {UptimeStrip.Length(s.Length)}", s.Cause ?? "arrêt normal"];
            for (var i = 0; i < cells.Length; i++)
            {
                var text = Note(13.5, default, cells[i]);
                Grid.SetColumn(text, i + 1);
                row.Children.Add(text);
            }
            _stops.Children.Add(row);
        }
    }
}
