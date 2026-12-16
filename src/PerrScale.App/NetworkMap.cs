using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using PerrScale.Core.Signaling;

namespace PerrScale.App;

/// <summary>
/// Schéma du réseau : cet ordinateur, le serveur, puis vos autres ordinateurs. Trait plein : relié ; pointillé : non relié.
/// Des paquets le parcourent quand l'état change, puis de temps en temps si la fenêtre est au premier plan.
/// </summary>
public sealed class NetworkMap : Animated
{
    private const int MaxRows = 4;
    private const double RowHeight = 30, Box = 38;
    private (string Name, PresenceState? State)[] _computers = [];
    private string _server = "", _local = "";
    private bool _connected;

    protected override double Seconds => 1.5;

    public NetworkMap()
    {
        OnHover = false;
        Intro = true;
        Pace.Every(this, 7, () => { if (_connected) Play(); });
    }

    public void Show(string local, string server, bool connected, (string Name, PresenceState? State)[] computers)
    {
        if (local == _local && server == _server && connected == _connected && computers.SequenceEqual(_computers)) return;
        var changed = connected != _connected || !computers.SequenceEqual(_computers);
        (_local, _server, _connected, _computers) = (local, server, connected, computers);
        InvalidateMeasure();
        InvalidateVisual();
        if (changed && connected && IsLoaded) Play();
        AutomationProperties.SetName(this, $"{local}, {(connected ? "relié à" : "non relié à")} {server}. " + (computers.Length == 0 ? "Aucun autre ordinateur enregistré." : string.Join(", ", computers.Select(c => $"{c.Name} : {Ui.Describe(c.State).Text}"))));
    }

    private static bool Reachable(PresenceState? s) => s is PresenceState.Online or PresenceState.Locked;

    protected override Size MeasureOverride(Size available) =>
        new(double.IsInfinity(available.Width) ? 600 : available.Width, Math.Max(88, Math.Clamp(_computers.Length, 1, MaxRows + (_computers.Length > MaxRows ? 1 : 0)) * RowHeight));

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < 300) return;
        Brush ink = Foreground, muted = (Brush)FindResource("Muted"), edge = (Brush)FindResource("Edge");
        var face = new Typeface((FontFamily)FindResource("Body"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        Pen solid = new(ink, 1.2), dashed = new(edge, 1) { DashStyle = new DashStyle([3, 4], 0) };
        // La carte se construit à l'apparition ; ensuite, seuls les paquets bougent.
        var build = Introducing && Progress < 1 ? Ease(Progress * 1.4) : 1;

        var middle = Math.Round(ActualHeight / 2 - 10) + 0.5;
        double serverX = Math.Round(ActualWidth * 0.4), listX = Math.Round(ActualWidth * 0.7), elbow = Math.Round((serverX + Box + listX) / 2) + 0.5;

        // Cet ordinateur
        dc.DrawRectangle(null, solid, new Rect(0.5, middle - 13, Box, 25));
        dc.DrawLine(solid, new Point(0.5 + Box / 2, middle + 12), new Point(0.5 + Box / 2, middle + 18));
        dc.DrawLine(solid, new Point(0.5 + Box / 2 - 9, middle + 18), new Point(0.5 + Box / 2 + 9, middle + 18));
        Label(_local, 0, middle + 26, serverX - 20, ink);

        // Serveur
        var serverPen = _connected ? solid : new Pen(edge, 1.2);
        foreach (var y in new[] { middle - 15, middle + 2 })
        {
            dc.DrawRectangle(null, serverPen, new Rect(serverX + 0.5, y, Box, 13));
            dc.DrawRectangle(_connected ? ink : edge, null, new Rect(serverX + 6, y + 4.5, 4, 4));
        }
        Label(_server, serverX, middle + 26, listX - serverX - 14, _connected ? ink : muted);
        Wire([new(Box + 10, middle), new(serverX - 9, middle)], _connected);

        // Les autres
        if (_computers.Length == 0)
        {
            Wire([new(serverX + Box + 10, middle), new(listX - 10, middle)], false);
            dc.DrawRectangle(null, dashed, new Rect(listX + 0.5, middle - 6, 11, 11));
            Label("aucun autre ordinateur", listX + 22, middle - 10, ActualWidth - listX - 22, muted);
            return;
        }
        var rows = Math.Min(_computers.Length, MaxRows);
        var lines = rows + (_computers.Length > MaxRows ? 1 : 0);
        var top = middle - (lines - 1) * RowHeight / 2;
        if (top < 9) top = 9.5;
        // Les liaisons actives par-dessus : elles partagent le départ du tracé avec les pointillés.
        foreach (var i in Enumerable.Range(0, rows).OrderBy(i => Reachable(_computers[i].State)))
        {
            var y = Math.Round(top + i * RowHeight) + 0.5;
            var (name, state) = _computers[i];
            var up = _connected && Reachable(state);
            Wire(Math.Abs(y - middle) < 1 ? [new(serverX + Box + 10, middle), new(listX - 10, middle)] : [new(serverX + Box + 10, middle), new(elbow, middle), new(elbow, y), new(listX - 10, y)], up, second: true);
            var box = new Rect(listX + 0.5, y - 5.5, 11, 11);
            dc.DrawRectangle(up ? ink : null, up ? solid : new Pen(edge, 1.2), box);
            Label(name, listX + 22, y - 10, ActualWidth - listX - 22, up ? ink : muted);
        }
        if (lines > rows) Label($"et {_computers.Length - rows} de plus", listX + 22, top + rows * RowHeight - 10, ActualWidth - listX - 22, muted);

        void Label(string text, double x, double y, double width, Brush brush)
        {
            if (width < 20 || text.Length == 0) return;
            dc.PushOpacity(build);
            dc.DrawText(new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, 13.5, brush, dpi) { MaxTextWidth = width, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis }, new Point(x, y));
            dc.Pop();
        }

        void Wire(Point[] path, bool linked, bool second = false)
        {
            var total = path.Zip(path.Skip(1), (a, b) => (b - a).Length).Sum();
            var left = total * build;
            for (var i = 1; i < path.Length && left > 0; i++)
            {
                var step = path[i] - path[i - 1];
                var part = Math.Min(1, left / step.Length);
                dc.DrawLine(linked ? solid : dashed, path[i - 1], path[i - 1] + step * part);
                left -= step.Length;
            }
            if (!linked || Progress >= 1) return;
            // Première moitié : jusqu'au serveur ; seconde : du serveur vers les ordinateurs allumés.
            for (var n = 0; n < 2; n++)
            {
                var at = (Progress * 2 - (second ? 1 : 0)) * 1.1 - n * 0.1;
                if (at is <= 0 or >= 1) continue;
                var distance = total * at * at * (3 - 2 * at);
                for (var i = 1; i < path.Length; i++)
                {
                    var step = path[i] - path[i - 1];
                    if (distance <= step.Length) { var p = path[i - 1] + step * (distance / step.Length); dc.DrawRectangle(ink, null, new Rect(p.X - 2.5, p.Y - 2.5, 5, 5)); break; }
                    distance -= step.Length;
                }
            }
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);
    private sealed class Peer(NetworkMap owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
    }
}
