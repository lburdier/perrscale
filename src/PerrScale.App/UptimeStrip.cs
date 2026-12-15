using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using PerrScale.Core.Monitoring;

namespace PerrScale.App;

/// <summary>
/// Frise d'activité, une ligne par jour. L'état est porté par la hauteur (allumé : pleine ; veille : moitié ; éteint : un trait),
/// jamais par la couleur seule. Le rouge est réservé aux coupures brutales.
/// </summary>
public sealed class UptimeStrip : FrameworkElement
{
    private const double Left = 92, Top = 22, RowGap = 5;
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private StateSpan[] _spans = [];
    private DateTime _lastDay = DateTime.Today;
    private int _days = 7;
    private readonly ToolTip _tip = new() { Placement = System.Windows.Controls.Primitives.PlacementMode.Relative };

    public UptimeStrip()
    {
        ToolTip = _tip;
        ToolTipService.SetInitialShowDelay(this, 0);
        ToolTipService.SetShowDuration(this, int.MaxValue);
    }

    public void Show(StateSpan[] spans, int days)
    {
        (_spans, _days, _lastDay) = (spans, days, DateTime.Today);
        InvalidateMeasure();
        InvalidateVisual();
    }

    private double RowHeight => _days > 10 ? 8 : 15;
    private double Plot => Math.Max(1, ActualWidth - Left);
    protected override Size MeasureOverride(Size available) => new(double.IsInfinity(available.Width) ? 600 : available.Width, Top + _days * (RowHeight + RowGap));

    private Brush Find(string key) => (Brush)FindResource(key);
    private FormattedText Text(string text, string brush) => new(text, French, FlowDirection.LeftToRight, new Typeface((FontFamily)FindResource("Body"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 12, Find(brush), VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // toute la surface répond au survol
        Brush ink = Find("Ink"), faint = Find("Faint"), edge = Find("Edge"), bad = Find("Bad"), line = Find("Line");
        for (var h = 0; h <= 24; h += 6)
        {
            var x = Math.Round(Left + Plot * h / 24.0);
            var label = Text($"{h} h", "Muted");
            dc.DrawText(label, new Point(h == 24 ? x - label.Width : h == 0 ? x : x - label.Width / 2, 0));
            if (h is > 0 and < 24) dc.DrawRectangle(line, null, new Rect(x, Top - 4, 1, _days * (RowHeight + RowGap)));
        }
        for (var i = 0; i < _days; i++)
        {
            var day = _lastDay.AddDays(i - _days + 1);
            var y = Top + i * (RowHeight + RowGap);
            if (_days <= 10 || i % 3 == (_days - 1) % 3)
            {
                var label = Text(day == DateTime.Today ? "aujourd'hui" : day.ToString("ddd d MMM", French), "Muted");
                dc.DrawText(label, new Point(0, y + (RowHeight - label.Height) / 2));
            }
            foreach (var s in _spans)
            {
                double from = (s.From.LocalDateTime - day).TotalHours, to = (s.To.LocalDateTime - day).TotalHours;
                if (to < 0 || from >= 24 || s.State == MachineState.Unknown) continue;
                double x0 = Left + Plot * Math.Max(0, from) / 24, x1 = Left + Plot * Math.Min(24, to) / 24;
                var height = s.State switch { MachineState.On => RowHeight, MachineState.Sleeping => RowHeight / 2, _ => 2 };
                if (s.State == MachineState.Off)
                {
                    // Un redémarrage de 30 secondes serait invisible : on garantit une coupure de 3 px, bordée du fond.
                    var cut = Math.Max(3, x1 - x0);
                    dc.DrawRectangle(Find("Bg"), null, new Rect(x0, y, cut, RowHeight));
                    if (s.Unexpected && from >= 0) dc.DrawRectangle(bad, null, new Rect(x0, y - 2, 3, RowHeight + 4));
                    if (x1 - x0 > 3) dc.DrawRectangle(edge, null, new Rect(x0 + 3, y + RowHeight - 2, x1 - x0 - 3, 2));
                }
                else dc.DrawRectangle(s.State == MachineState.On ? ink : faint, null, new Rect(x0, y + RowHeight - height, Math.Max(1, x1 - x0), height));
            }
            // Les coupures courtes sont repeintes au-dessus de la période allumée qui les suit.
            foreach (var s in _spans.Where(s => s.State == MachineState.Off && s.Length < TimeSpan.FromMinutes(15) && s.From.LocalDateTime.Date == day))
            {
                var x = Left + Plot * (s.From.LocalDateTime - day).TotalHours / 24;
                dc.DrawRectangle(s.Unexpected ? bad : Find("Bg"), null, new Rect(x, y - (s.Unexpected ? 2 : 0), 3, RowHeight + (s.Unexpected ? 4 : 0)));
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        var row = (int)((p.Y - Top) / (RowHeight + RowGap));
        var text = "";
        if (p.X >= Left && p.Y >= Top && row < _days)
        {
            var time = _lastDay.AddDays(row - _days + 1).AddHours((p.X - Left) / Plot * 24);
            var margin = TimeSpan.FromHours(24 * 5 / Plot); // cible élargie à 5 px autour des coupures brèves
            var span = _spans.Where(s => s.State == MachineState.Off).FirstOrDefault(s => time >= s.From.LocalDateTime - margin && time <= s.To.LocalDateTime + margin)
                ?? _spans.FirstOrDefault(s => time >= s.From.LocalDateTime && time <= s.To.LocalDateTime);
            if (span is { State: not MachineState.Unknown }) text = Describe(span);
        }
        _tip.Content = text;
        _tip.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        (_tip.HorizontalOffset, _tip.VerticalOffset) = (p.X + 14, p.Y + 16);
    }

    public static string Describe(StateSpan s)
    {
        var what = s.State switch { MachineState.On => "Allumé", MachineState.Sleeping => "En veille", _ => s.Unexpected ? "Coupure brutale" : "Éteint" };
        var range = s.From.LocalDateTime.Date == s.To.LocalDateTime.Date ? $"{s.From.LocalDateTime:ddd d, HH:mm} – {s.To.LocalDateTime:HH:mm}" : $"{s.From.LocalDateTime:ddd d, HH:mm} – {s.To.LocalDateTime:ddd d, HH:mm}";
        return $"{what} · {Length(s.Length)}\n{range}{(s.Cause is null ? "" : "\n" + s.Cause)}";
    }

    public static string Length(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays} j {t.Hours} h" : t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes:00}" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min" : $"{(int)t.TotalSeconds} s";

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);
    private sealed class Peer(UptimeStrip owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetNameCore() => "Frise d'activité ; le détail figure dans la liste des arrêts.";
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
    }
}
