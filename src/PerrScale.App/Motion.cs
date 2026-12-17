using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace PerrScale.App;

/// <summary>Propriétés posées sur un bouton, une section ou une ligne, et lues par leur modèle d'affichage.</summary>
public static class Deco
{
    /// <summary>Nom d'une icône de <see cref="Icon"/>.</summary>
    public static readonly DependencyProperty IconProperty = DependencyProperty.RegisterAttached("Icon", typeof(string), typeof(Deco));
    public static string? GetIcon(DependencyObject o) => (string?)o.GetValue(IconProperty);
    public static void SetIcon(DependencyObject o, string? value) => o.SetValue(IconProperty, value);

    /// <summary>Le survol de cet élément anime les icônes qu'il contient.</summary>
    public static readonly DependencyProperty HoverProperty = DependencyProperty.RegisterAttached("Hover", typeof(bool), typeof(Deco));
    public static bool GetHover(DependencyObject o) => (bool)o.GetValue(HoverProperty);
    public static void SetHover(DependencyObject o, bool value) => o.SetValue(HoverProperty, value);
}

/// <summary>
/// Dessin animé par <see cref="Progress"/>, de 0 à 1. À 1 il est au repos : sans animation, il s'affiche simplement terminé.
/// Le réglage Windows « effets d'animation » est respecté. Aucune animation ne tourne en continu sur les pages : une image
/// immobile ne coûte rien, ni au processeur, ni à la bande passante quand cet ordinateur est regardé à distance.
/// </summary>
public abstract class Animated : FrameworkElement
{
    public static bool Enabled => SystemParameters.ClientAreaAnimation;

    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(nameof(Progress), typeof(double), typeof(Animated),
        new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(typeof(Animated),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty IntroProperty = DependencyProperty.Register(nameof(Intro), typeof(bool), typeof(Animated));
    public static readonly DependencyProperty OnHoverProperty = DependencyProperty.Register(nameof(OnHover), typeof(bool), typeof(Animated), new PropertyMetadata(true));

    public double Progress { get => (double)GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    /// <summary>S'anime à l'affichage, un peu plus tard s'il est plus bas dans la fenêtre.</summary>
    public bool Intro { get => (bool)GetValue(IntroProperty); set => SetValue(IntroProperty, value); }
    /// <summary>S'anime au survol du bouton, de la section ou de la ligne qui le contient.</summary>
    public bool OnHover { get => (bool)GetValue(OnHoverProperty); set => SetValue(OnHoverProperty, value); }

    protected virtual double Seconds => 0.7;
    protected bool Introducing { get; private set; }
    private UIElement? _source;

    protected Animated()
    {
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
    }

    protected static double Ease(double p) => 1 - Math.Pow(1 - Math.Clamp(p, 0, 1), 3);

    private void Attach()
    {
        Detach();
        if (OnHover)
        {
            DependencyObject? at = this;
            do at = VisualTreeHelper.GetParent(at); while (at is not (null or ButtonBase or HeaderedContentControl) && !Deco.GetHover(at));
            _source = at as UIElement ?? this;
            _source.MouseEnter += OnEnter;
            if (_source is ToggleButton toggle) toggle.Checked += OnChecked;
        }
        if (Intro && Window.GetWindow(this) is { } window) Play(Math.Clamp(TransformToAncestor(window).Transform(default).Y / 1600, 0, 0.5), introducing: true);
    }

    private void Detach()
    {
        if (_source is null) return;
        _source.MouseEnter -= OnEnter;
        if (_source is ToggleButton toggle) toggle.Checked -= OnChecked;
        _source = null;
    }

    private void OnEnter(object sender, MouseEventArgs e) => Play();
    private void OnChecked(object sender, RoutedEventArgs e) => Play();

    public void Play(double delay = 0, bool introducing = false)
    {
        if (!Enabled || !IsVisible) return;
        Introducing = introducing;
        // Le temps d'attente fait partie de l'animation : sinon le dessin terminé clignoterait avant de commencer.
        var frames = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(delay + Seconds), FillBehavior = FillBehavior.Stop };
        frames.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, TimeSpan.Zero));
        frames.KeyFrames.Add(new LinearDoubleKeyFrame(0, TimeSpan.FromSeconds(delay)));
        frames.KeyFrames.Add(new LinearDoubleKeyFrame(1, TimeSpan.FromSeconds(delay + Seconds)));
        BeginAnimation(ProgressProperty, frames);
    }
}

/// <summary>
/// Icône au trait, sur une grille de 16 unités calée sur les pixels. Chaque morceau a son geste : se tracer, tourner, balancer,
/// glisser ou clignoter. Tous reviennent à leur place.
/// </summary>
public sealed class Icon : Animated
{
    private enum Move { Still, Trace, Spin, Swing, Shift, Blink }
    private sealed record Part(Geometry Shape, double Length, Move Move, bool Filled, double A, double X, double Y, double Delay);

    private static Part Make(string data, Move move, double a = 0, double x = 8, double y = 8, double delay = 0, bool filled = false)
    {
        var shape = Geometry.Parse(data);
        shape.Freeze();
        // Longueur du plus long tracé : les pointillés, qui servent à dessiner progressivement, repartent de zéro à chaque tracé.
        var longest = 0d;
        foreach (var figure in shape.GetFlattenedPathGeometry(0.05, ToleranceType.Absolute).Figures)
        {
            var length = 0d;
            var at = figure.StartPoint;
            void To(Point p) { length += (p - at).Length; at = p; }
            foreach (var segment in figure.Segments)
                if (segment is PolyLineSegment many) foreach (var p in many.Points) To(p);
                else if (segment is LineSegment one) To(one.Point);
            if (figure.IsClosed) To(figure.StartPoint);
            longest = Math.Max(longest, length);
        }
        return new Part(shape, longest, move, filled, a, x, y, delay);
    }
    private static Part Still(string d) => Make(d, Move.Still);
    private static Part Trace(string d, double delay = 0) => Make(d, Move.Trace, delay: delay);
    private static Part Spin(string d, double angle, double x = 8, double y = 8) => Make(d, Move.Spin, angle, x, y);
    private static Part Swing(string d, double angle, double x, double y) => Make(d, Move.Swing, angle, x, y);
    private static Part Shift(string d, double x, double y, bool filled = false) => Make(d, Move.Shift, x: x, y: y, filled: filled);
    private static Part Blink(string d, double delay = 0, bool filled = false) => Make(d, Move.Blink, delay: delay, filled: filled);

    private const string Screen = "M0.5,1.5 H15.5 V11.5 H0.5 Z M8,11.5 V14.5 M4.5,14.5 H11.5", Folder = "M0.5,2.5 H6 L8,4.5 H15.5 V13.5 H0.5 Z", Tray = "M1.5,11 V14.5 H14.5 V11";

    private static readonly Dictionary<string, Func<Part[]>> Drawings = new()
    {
        ["home"] = () => [Trace("M1,8 L8,1.5 L15,8"), Still("M3.5,6 V14.5 H12.5 V6"), Trace("M6.5,14.5 V9.5 H9.5 V14.5", 0.3)],
        ["computers"] = () => [Still(Screen), Shift("M5.5,3.5 L10.5,6 L8.2,6.8 L7.2,9.2 Z", 2.5, 0, filled: true)],
        ["health"] = () => [Trace("M0.5,8.5 H4 L6,2.5 L9.5,13.5 L11.5,8.5 H15.5")],
        ["renders"] = () => [Spin("M8,1 L14.06,4.5 V11.5 L8,15 L1.94,11.5 V4.5 Z M8,8 L14.06,4.5 M8,8 L1.94,4.5 M8,8 V15", 120)],
        ["journal"] = () => [Still("M2.5,0.5 H13.5 V15.5 H2.5 Z"), Trace("M5,4.5 H11"), Trace("M5,7.5 H11", 0.25), Trace("M5,10.5 H9", 0.5)],
        ["lock"] = () => [Still("M2.5,7.5 H13.5 V15.5 H2.5 Z M8,10.5 V12.5"), Shift("M5,7.5 V4 A3,3 0 0 1 11,4 V7.5", 0, -2)],
        ["settings"] = () => [Still("M0.5,3.5 H15.5 M0.5,8.5 H15.5 M0.5,13.5 H15.5"), Shift("M3,2 H6 V5 H3 Z", 6, 0, true), Shift("M10,7 H13 V10 H10 Z", -6, 0, true), Shift("M5,12 H8 V15 H5 Z", 4, 0, true)],
        ["server"] = () => [Still("M1.5,1.5 H14.5 V6.5 H1.5 Z M1.5,9.5 H14.5 V14.5 H1.5 Z M8,4 H12 M8,12 H12"), Blink("M3.5,3 H5.5 V5 H3.5 Z", 0, true), Blink("M3.5,11 H5.5 V13 H3.5 Z", 0.3, true)],
        ["copy"] = () => [Still("M5.5,5.5 H14.5 V14.5 H5.5 Z"), Shift("M10.5,5.5 V1.5 H1.5 V10.5 H5.5", -1.5, -1.5)],
        ["check"] = () => [Trace("M2,8.5 L6.5,13 L14.5,3.5")],
        ["refresh"] = () => [Spin("M13.5,8 A5.5,5.5 0 1 1 11.9,4.1 M12.5,0.5 V4.5 H8.5", 360)],
        ["key"] = () => [Swing("M7.5,8 A3,3 0 1 1 1.5,8 A3,3 0 1 1 7.5,8 H14.5 V11 M11.5,8 V10.5", 28, 4.5, 8)],
        ["incoming"] = () => [Still("M9,1.5 H14.5 V14.5 H9"), Shift("M0.5,8 H9.5 M6,4.5 L9.5,8 L6,11.5", 3, 0)],
        ["cursor"] = () => [Shift("M2.5,1.5 L14,6.5 L9,8.5 L7,13.5 Z", 2, 2)],
        ["person"] = () => [Shift("M11,4 A3,3 0 1 1 5,4 A3,3 0 1 1 11,4", 0, -1), Still("M1.5,15 V13.5 A4,4 0 0 1 5.5,9.5 H10.5 A4,4 0 0 1 14.5,13.5 V15")],
        ["shield"] = () => [Still("M8,0.5 L14.5,3 V8 C14.5,12 11.5,14.5 8,15.5 C4.5,14.5 1.5,12 1.5,8 V3 Z"), Trace("M5,8 L7.2,10.2 L11.2,5.8")],
        ["phone"] = () => [Still("M3.5,0.5 H12.5 V15.5 H3.5 Z M7,13 H9"), Trace("M5.5,6.5 L7.3,8.3 L10.5,4.5")],
        ["moon"] = () => [Swing("M14,9.5 A6.5,6.5 0 1 1 6.5,2 A5,5 0 0 0 14,9.5 Z", -22, 8, 8)],
        ["list"] = () => [Trace("M0.5,3.5 L2.5,5.5 L5.5,1.5"), Still("M8,3.5 H15.5 M8,12 H15.5"), Trace("M0.5,12 L2.5,14 L5.5,10", 0.35)],
        ["eye"] = () => [Still("M0.5,8 C3,3.5 5.5,2.5 8,2.5 C10.5,2.5 13,3.5 15.5,8 C13,12.5 10.5,13.5 8,13.5 C5.5,13.5 3,12.5 0.5,8 Z"), Shift("M10,8 A2,2 0 1 1 6,8 A2,2 0 1 1 10,8 Z", 2.5, 0, true)],
        ["fingerprint"] = () => [Trace("M1.5,11 V7.5 A6.5,6.5 0 0 1 14.5,7.5 V11"), Trace("M4,13.5 V7.5 A4,4 0 0 1 12,7.5 V13.5", 0.15), Trace("M6.5,15.5 V7.5 A1.5,1.5 0 0 1 9.5,7.5 V15.5", 0.3)],
        ["cloud"] = () => [Still("M5,12.5 H4 A3.5,3.5 0 0 1 4,5.5 A4.3,4.3 0 0 1 12.2,6 A3.25,3.25 0 0 1 12,12.5 H11"), Shift("M8,15.5 V8.5 M5.5,11 L8,8.5 L10.5,11", 0, -2)],
        ["chip"] = () => [Still("M3.5,3.5 H12.5 V12.5 H3.5 Z"), Trace("M6,3.5 V0.5 M10,3.5 V0.5 M6,12.5 V15.5 M10,12.5 V15.5 M3.5,6 H0.5 M3.5,10 H0.5 M12.5,6 H15.5 M12.5,10 H15.5"), Blink("M6.5,6.5 H9.5 V9.5 H6.5 Z", 0.2, true)],
        ["download"] = () => [Still(Tray), Shift("M8,0.5 V10.5 M4.5,7 L8,10.5 L11.5,7", 0, 2.5)],
        ["external"] = () => [Still("M8,3.5 H1.5 V14.5 H12.5 V8"), Shift("M6.5,9.5 L14.5,1.5 M9.5,1.5 H14.5 V6.5", 1.5, -1.5)],
        ["info"] = () => [Still("M1.5,1.5 H14.5 V14.5 H1.5 Z M8,7 V12"), Blink("M7.2,4 H8.8 V5.6 H7.2 Z", 0, true)],
        ["bolt"] = () => [Trace("M9,0.5 L3,9 H7.5 L6.5,15.5 L13,6.5 H8.5 Z")],
        ["pencil"] = () => [Swing("M1.5,14.5 L2.5,10.5 L11.5,1.5 L14.5,4.5 L5.5,13.5 Z M9.5,3.5 L12.5,6.5", -10, 1.5, 14.5)],
        ["minimize"] = () => [Shift("M2.5,12.5 H13.5", 0, 2)],
        ["cross"] = () => [Spin("M3,3 L13,13 M13,3 L3,13", 90)],
        ["bars"] = () => [Trace("M1.5,14.5 V11"), Trace("M5.5,14.5 V8", 0.15), Trace("M9.5,14.5 V5", 0.3), Trace("M13.5,14.5 V1.5", 0.45)],
        ["keyboard"] = () => [Still("M0.5,3.5 H15.5 V12.5 H0.5 Z"), Blink("M3,6.5 H4.5 M9,6.5 H10.5"), Blink("M6,6.5 H7.5 M12,6.5 H13.5", 0.3), Trace("M4.5,9.5 H11.5")],
        ["windows"] = () => [Blink("M1.5,1.5 H6.5 V6.5 H1.5 Z"), Blink("M9.5,1.5 H14.5 V6.5 H9.5 Z", 0.15), Blink("M9.5,9.5 H14.5 V14.5 H9.5 Z", 0.3), Blink("M1.5,9.5 H6.5 V14.5 H1.5 Z", 0.45)],
        ["folder"] = () => [Still(Folder), Trace("M3,8.5 H13")],
        ["folder-plus"] = () => [Still(Folder), Spin("M8,6.5 V11.5 M5.5,9 H10.5", 90, 8, 9)],
        ["type"] = () => [Still("M1.5,5 V2.5 H9.5 V5 M5.5,2.5 V13.5 M3.5,13.5 H7.5"), Blink("M13.5,1.5 V14.5")],
        ["power"] = () => [Trace("M4.5,3.5 A6,6 0 1 0 11.5,3.5"), Shift("M8,0.5 V7.5", 0, -1)],
        ["expand"] = () => [Shift("M10,1.5 H14.5 V6", 1.2, -1.2), Shift("M6,14.5 H1.5 V10", -1.2, 1.2), Shift("M1.5,6 V1.5 H6", -1.2, -1.2), Shift("M14.5,10 V14.5 H10", 1.2, 1.2)],
        ["play"] = () => [Shift("M4.5,2.5 L12.5,8 L4.5,13.5 Z", 2, 0)],
        ["screen"] = () => [Still(Screen), Trace("M3,8.5 L7,4.5 M6.5,8.5 L10.5,4.5")],
        ["screens"] = () => [Still("M4.5,4.5 H15.5 V13.5 H4.5 Z"), Shift("M11.5,4.5 V0.5 H0.5 V9.5 H4.5", -1, -1)],
        // États d'un ordinateur : la forme les distingue, pas seulement la couleur.
        ["screen-on"] = () => [Still(Screen), Blink("M3,4 H13 V9 H3 Z", 0, true)],
        ["screen-locked"] = () => [Still(Screen), Still("M5.5,6.5 H10.5 V9.5 H5.5 Z"), Shift("M6.5,6.5 V5 A1.5,1.5 0 0 1 9.5,5 V6.5", 0, -1)],
        ["screen-sleep"] = () => [Still(Screen), Trace("M6,4.5 H10 L6,8.5 H10")],
        ["screen-off"] = () => [Still(Screen)]
    };
    private static readonly Dictionary<string, Part[]> Ready = [];

    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind), typeof(string), typeof(Icon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, (o, e) =>
        {
            var icon = (Icon)o;
            icon.Visibility = string.IsNullOrEmpty((string?)e.NewValue) ? Visibility.Collapsed : Visibility.Visible;
            if (icon.IsLoaded && e.OldValue is not null) icon.Play();
        }));
    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(nameof(Stroke), typeof(double), typeof(Icon), new FrameworkPropertyMetadata(1.2, FrameworkPropertyMetadataOptions.AffectsRender));

    public string? Kind { get => (string?)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    /// <summary>Épaisseur du trait à l'écran, quelle que soit la taille de l'icône.</summary>
    public double Stroke { get => (double)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }

    static Icon()
    {
        // Valeurs par défaut, et non fixées dans le constructeur : un modèle d'affichage doit pouvoir les changer.
        WidthProperty.OverrideMetadata(typeof(Icon), new FrameworkPropertyMetadata(16d));
        HeightProperty.OverrideMetadata(typeof(Icon), new FrameworkPropertyMetadata(16d));
    }
    public Icon() => Visibility = Visibility.Collapsed;

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // toute la surface réagit au survol
        if (Kind is not { } kind || !Drawings.TryGetValue(kind, out var drawing) || ActualWidth <= 0) return;
        if (!Ready.TryGetValue(kind, out var parts)) Ready[kind] = parts = drawing();

        var scale = ActualWidth / 16;
        var width = Stroke / scale;
        dc.PushTransform(new ScaleTransform(scale, scale));
        foreach (var part in parts)
        {
            var linear = Math.Clamp((Progress - part.Delay) / (1 - part.Delay), 0, 1);
            var p = Ease(linear);
            var move = Introducing && Progress < 1 ? part.Filled ? Move.Blink : Move.Trace : part.Move; // à l'apparition, tout se trace
            var pushed = 1;
            switch (move)
            {
                case Move.Spin: dc.PushTransform(new RotateTransform(part.A * p, part.X, part.Y)); break;
                case Move.Swing: dc.PushTransform(new RotateTransform(part.A * Math.Sin(linear * Math.PI * 3) * (1 - linear), part.X, part.Y)); break;
                case Move.Shift: dc.PushTransform(new TranslateTransform(part.X * Math.Sin(p * Math.PI), part.Y * Math.Sin(p * Math.PI))); break;
                case Move.Blink: dc.PushOpacity(linear >= 1 || (int)(linear * 4) % 2 == 1 ? 1 : 0.1); break;
                default: pushed = 0; break;
            }
            if (part.Filled) dc.DrawGeometry(Foreground, null, part.Shape);
            else
            {
                var pen = new Pen(Foreground, width);
                if (move == Move.Trace && p < 1)
                {
                    if (p <= 0) { if (pushed == 1) dc.Pop(); continue; }
                    pen.DashStyle = new DashStyle([part.Length * p / width, part.Length * 2 / width], 0);
                    pen.DashCap = PenLineCap.Flat;
                }
                dc.DrawGeometry(null, pen, part.Shape);
            }
            if (pushed == 1) dc.Pop();
        }
        dc.Pop();
    }
}

/// <summary>Filet qui se trace de gauche à droite. <see cref="Mark"/> pose des repères de coupe au début et à cette abscisse.</summary>
public sealed class Rule : Animated
{
    public static readonly DependencyProperty MarkProperty = DependencyProperty.Register(nameof(Mark), typeof(double), typeof(Rule), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    public double Mark { get => (double)GetValue(MarkProperty); set => SetValue(MarkProperty, value); }
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(nameof(Fill), typeof(Brush), typeof(Rule), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }

    protected override double Seconds => Mark > 0 ? 0.9 : 0.45;

    protected override void OnRender(DrawingContext dc)
    {
        var reach = ActualWidth * Ease(Progress);
        dc.DrawRectangle(Fill ?? Foreground, null, new Rect(0, 0, reach, 1));
        if (Mark <= 0) return;
        foreach (var x in new[] { 0, Mark })
            if (reach > x) dc.DrawRectangle(Foreground, null, new Rect(x, 0, 1, Math.Min(7, (reach - x) / 12)));
    }
}

/// <summary>Point d'état carré. Quand la liaison est active, une onde s'en échappe de temps en temps.</summary>
public sealed class Beacon : Animated
{
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(nameof(Fill), typeof(Brush), typeof(Beacon), new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));
    public Brush Fill { get => (Brush)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public static readonly DependencyProperty LiveProperty = DependencyProperty.Register(nameof(Live), typeof(bool), typeof(Beacon), new PropertyMetadata(false, (o, e) => { if ((bool)e.NewValue) ((Beacon)o).Play(); }));
    public bool Live { get => (bool)GetValue(LiveProperty); set => SetValue(LiveProperty, value); }

    protected override double Seconds => 1.1;
    public Beacon() => Pace.Every(this, 5, () => { if (Live) Play(); });

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Fill, null, new Rect(RenderSize));
        if (Progress >= 1) return;
        var grow = 7 * Ease(Progress);
        dc.PushOpacity(1 - Progress);
        dc.DrawRectangle(null, new Pen(Fill, 1), new Rect(-grow, -grow, ActualWidth + 2 * grow, ActualHeight + 2 * grow));
        dc.Pop();
    }
}

internal static class Pace
{
    /// <summary>Répète une action tant que l'élément est affiché et sa fenêtre au premier plan.</summary>
    public static void Every(FrameworkElement element, double seconds, Action action)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(seconds) };
        timer.Tick += (_, _) => { if (element.IsVisible && Window.GetWindow(element) is { IsActive: true }) action(); };
        element.Loaded += (_, _) => timer.Start();
        element.Unloaded += (_, _) => timer.Stop();
    }
}

/// <summary>Interrupteur dont le curseur glisse.</summary>
public sealed class ToggleTrack : FrameworkElement
{
    private static readonly DependencyProperty PositionProperty = DependencyProperty.Register("Position", typeof(double), typeof(ToggleTrack), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty IsOnProperty = DependencyProperty.Register(nameof(IsOn), typeof(bool?), typeof(ToggleTrack), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, (o, e) =>
    {
        var (track, to) = ((ToggleTrack)o, true.Equals(e.NewValue) ? 1d : 0d);
        var animate = Animated.Enabled && track.IsLoaded;
        track.BeginAnimation(PositionProperty, new DoubleAnimation(to, TimeSpan.FromSeconds(animate ? 0.2 : 0)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }));
    public bool? IsOn { get => (bool?)GetValue(IsOnProperty); set => SetValue(IsOnProperty, value); }

    /// <summary>Repris du thème : change de valeur, donc redessine, quand l'apparence change.</summary>
    public static readonly DependencyProperty InkProperty = DependencyProperty.Register(nameof(Ink), typeof(Brush), typeof(ToggleTrack), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public Brush? Ink { get => (Brush?)GetValue(InkProperty); set => SetValue(InkProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        var position = (double)GetValue(PositionProperty);
        var frame = new Rect(0.5, 0.5, ActualWidth - 1, ActualHeight - 1);
        dc.DrawRectangle((Brush)FindResource("Bg"), new Pen((Brush)FindResource("Off"), 1), frame);
        dc.PushOpacity(position);
        dc.DrawRectangle(Ink, new Pen(Ink, 1), frame);
        dc.Pop();
        dc.DrawRectangle((Brush)FindResource(position > 0.5 ? "OnAccent" : "Off"), null, new Rect(4 + position * (ActualWidth - 20), 4, 12, ActualHeight - 8));
    }
}

/// <summary>Deux écrans qui échangent des paquets, le temps d'établir une connexion.</summary>
public sealed class Handshake : Animated
{
    public Handshake()
    {
        OnHover = false;
        IsVisibleChanged += (_, _) =>
            BeginAnimation(ProgressProperty, IsVisible && Enabled ? new DoubleAnimation(0, 1, TimeSpan.FromSeconds(1.8)) { RepeatBehavior = RepeatBehavior.Forever } : null);
    }

    protected override void OnRender(DrawingContext dc)
    {
        const double w = 38, h = 25;
        double mid = h / 2 + 0.5, from = w + 14, to = ActualWidth - w - 14;
        var ink = new Pen(Foreground, 1.2);
        foreach (var x in new[] { 0.5, ActualWidth - w - 0.5 })
        {
            dc.DrawRectangle(null, ink, new Rect(x, 0.5, w, h));
            dc.DrawLine(ink, new Point(x + w / 2, h + 0.5), new Point(x + w / 2, h + 7.5));
            dc.DrawLine(ink, new Point(x + w / 2 - 9, h + 7.5), new Point(x + w / 2 + 9, h + 7.5));
        }
        if (to <= from) return;
        dc.DrawLine(new Pen((Brush)FindResource("Edge"), 1) { DashStyle = new DashStyle([2, 5], 0) }, new Point(from, mid), new Point(to, mid));
        // Trois paquets dans un sens, un dans l'autre ; au repos, un seul au milieu.
        if (Progress >= 1) { Packet(0.5, 1); return; }
        for (var i = 0; i < 3; i++) Packet(Progress * 1.3 - i * 0.09, 1);
        Packet(1 - ((Progress + 0.5) % 1) * 1.3, 0.5);

        void Packet(double at, double opacity)
        {
            if (at is < 0 or > 1) return;
            var eased = at * at * (3 - 2 * at);
            dc.PushOpacity(opacity);
            dc.DrawRectangle(Foreground, null, new Rect(from + (to - from) * eased - 2.5, mid - 2.5, 5, 5));
            dc.Pop();
        }
    }
}

/// <summary>Titre d'une page, avec son icône en grand à droite.</summary>
public sealed class PageHeader : DockPanel
{
    private readonly Icon _icon = new() { Width = 64, Height = 64, Stroke = 1.3, Intro = true, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(24, 6, 2, 0) };
    private readonly TightText _title = new() { Size = 76 };

    public PageHeader()
    {
        SetDock(_icon, Dock.Right);
        Children.Add(_icon);
        Children.Add(_title);
    }

    public string Text { get => _title.Text; set => _title.Text = value; }
    public string? Icon { get => _icon.Kind; set => _icon.Kind = value; }
}
