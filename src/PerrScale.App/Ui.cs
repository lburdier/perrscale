using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PerrScale.Core.Security;
using PerrScale.Core.Signaling;

namespace PerrScale.App;

/// <summary>Libellés et petits éléments partagés par les fenêtres.</summary>
internal static class Ui
{
    [DllImport("user32")] private static extern bool AllowSetForegroundWindow(int process);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern bool ShowWindow(nint window, int command);

    /// <summary>L'utilisateur vient de lancer ce processus : il cède son droit de passer devant à la fenêtre déjà ouverte.</summary>
    public static void ShareForeground() => AllowSetForegroundWindow(-1);

    /// <summary>Affiche la fenêtre devant les autres, qu'elle soit masquée, réduite ou recouverte.</summary>
    public static void BringToFront(Window w)
    {
        w.Show();
        var handle = new WindowInteropHelper(w).Handle;
        const int restore = 9;
        if (w.WindowState == WindowState.Minimized) ShowWindow(handle, restore); // rend aussi l'état agrandi d'avant la réduction
        w.Activate();
        if (GetForegroundWindow() == handle || w.Topmost) return;
        // Windows réserve le premier plan au programme en cours d'utilisation. Passer un instant « toujours visible »
        // place au moins la fenêtre au-dessus des autres, sans voler le clavier.
        w.Topmost = true;
        w.Topmost = false;
    }

    public static readonly (SessionPermissions Flag, string Label)[] Permissions =
    [
        (SessionPermissions.ViewScreen, "Voir l'écran"),
        (SessionPermissions.ControlInput, "Utiliser le clavier et la souris"),
        (SessionPermissions.Clipboard, "Partager le presse-papiers"),
        (SessionPermissions.FileRead, "Lire et télécharger des fichiers"),
        (SessionPermissions.FileWrite, "Envoyer, modifier et supprimer des fichiers"),
        (SessionPermissions.Power, "Verrouiller, redémarrer, éteindre")
    ];

    public static (string Text, string Brush) Describe(PresenceState? state) => state switch
    {
        PresenceState.Online => ("en ligne", "Good"),
        PresenceState.Locked => ("verrouillé", "Warn"),
        PresenceState.Sleeping => ("en veille", "Info"),
        PresenceState.Offline => ("hors ligne", "Off"),
        _ => ("état inconnu", "Off")
    };

    /// <summary>« garde active », « verrouillé par PerrScale, garde active », ou null s'il n'y a rien à dire.</summary>
    public static string? Describe(PresenceGuard guard) => guard switch
    {
        PresenceGuard.Watching => "garde active : se verrouille dès qu'on touche son clavier ou sa souris",
        PresenceGuard.Shielded => "écran verrouillé par PerrScale",
        PresenceGuard.Watching | PresenceGuard.Shielded => "écran verrouillé par PerrScale, garde active",
        _ => null
    };

    public static string Icon(PresenceState? state) => state switch
    {
        PresenceState.Online => "screen-on", PresenceState.Locked => "screen-locked", PresenceState.Sleeping => "screen-sleep", _ => "screen-off"
    };

    /// <summary>Confirme une action sur le bouton lui-même : coche et libellé pendant un instant, puis retour à l'état d'origine.</summary>
    public static async void Done(object sender, string text)
    {
        var button = (Button)sender;
        if (Deco.GetIcon(button) == "check") return;
        var (content, icon, width) = (button.Content, Deco.GetIcon(button), button.MinWidth);
        button.MinWidth = button.ActualWidth; // les voisins ne bougent pas
        button.Content = text;
        Deco.SetIcon(button, "check");
        await Task.Delay(1400);
        (button.Content, button.MinWidth) = (content, width);
        Deco.SetIcon(button, icon);
    }

    public static string Ago(DateTimeOffset? time)
    {
        if (time is not { } t) return "jamais";
        var d = DateTimeOffset.Now - t;
        if (d < TimeSpan.FromMinutes(1)) return "à l'instant";
        if (d < TimeSpan.FromHours(1)) return $"il y a {(int)d.TotalMinutes} min";
        if (d < TimeSpan.FromDays(1)) return $"il y a {(int)d.TotalHours} h";
        return t.LocalDateTime.ToString("d MMMM yyyy", CultureInfo.GetCultureInfo("fr-FR"));
    }

    public static string Size(long bytes)
    {
        string[] units = ["o", "Ko", "Mo", "Go", "To"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return value.ToString(unit == 0 || value >= 100 ? "0" : "0.0", CultureInfo.GetCultureInfo("fr-FR")) + " " + units[unit];
    }

    /// <summary>Copie un secret sans le laisser dans l'historique du presse-papiers ni le synchroniser avec une session distante.</summary>
    public static void Copy(string text, bool secret = false)
    {
        var data = new DataObject();
        data.SetText(text);
        if (secret) data.SetData("ExcludeClipboardContentFromMonitorProcessing", new System.IO.MemoryStream([1, 0, 0, 0]));
        try { Clipboard.SetDataObject(data, copy: true); }
        catch (System.Runtime.InteropServices.COMException) { /* presse-papiers tenu par une autre application */ }
    }

    /// <summary>Cases à cocher des droits ; chaque changement est transmis immédiatement.</summary>
    public static void FillPermissions(Panel panel, SessionPermissions current, Action<SessionPermissions> changed)
    {
        panel.Children.Clear();
        var value = current;
        foreach (var (flag, label) in Permissions)
        {
            var box = new CheckBox { Content = label, IsChecked = value.HasFlag(flag) };
            box.Checked += (_, _) => changed(value |= flag);
            box.Unchecked += (_, _) => changed(value &= ~flag);
            panel.Children.Add(box);
        }
    }

    public static ContextMenu Menu(UIElement target, params (string Header, bool Checked, Action Run)[] items)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (header, isChecked, run) in items)
        {
            var item = new MenuItem { Header = (isChecked ? "■  " : "     ") + char.ToLower(header[0]) + header[1..] };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
        return menu;
    }
}

/// <summary>Qualité du lien en segments, comme les étapes du carrousel de lburdier.fr : tous pleins sous 20 ms, un seul au-delà de 300 ms.</summary>
public sealed class LatencyMeter : FrameworkElement
{
    private const int Segments = 8;
    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(double), typeof(LatencyMeter), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        var filled = Math.Clamp((int)Math.Round(Segments - (Segments - 1) * Math.Log(Math.Max(Value, 20) / 20) / Math.Log(15)), 1, Segments);
        const double gap = 3;
        var width = (ActualWidth - gap * (Segments - 1)) / Segments;
        for (var i = 0; i < Segments; i++)
            dc.DrawRectangle((Brush)FindResource(i < filled ? "Ink" : "Edge"), null, new Rect(i * (width + gap), 0, width, ActualHeight));
    }
}

/// <summary>
/// Titre en Archivo à l'interlettrage serré. WPF ne sait pas régler l'espacement des lettres : le texte est composé glyphe par glyphe.
/// </summary>
public sealed class TightText : FrameworkElement
{
    private static readonly GlyphTypeface Face = new(new Uri("pack://application:,,,/PerrScale;component/Assets/Fonts/Archivo-SemiBold.ttf"));
    private const double Ascent = 0.78, Descent = 0.2, Leading = 0.94;

    private static DependencyProperty Register<T>(string name, T value) => DependencyProperty.Register(name, typeof(T), typeof(TightText),
        new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty TextProperty = Register("Text", "");
    public static readonly DependencyProperty SizeProperty = Register("Size", 64d);
    public static readonly DependencyProperty TrackingProperty = Register("Tracking", -0.04);
    public static readonly DependencyProperty FitProperty = Register("Fit", false);
    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(typeof(TightText),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    public double Tracking { get => (double)GetValue(TrackingProperty); set => SetValue(TrackingProperty, value); }
    /// <summary>Réduit la taille pour tenir sur une seule ligne au lieu d'aller à la ligne.</summary>
    public bool Fit { get => (bool)GetValue(FitProperty); set => SetValue(FitProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    /// <summary>À l'affichage et à chaque changement, les caractères défilent avant de se fixer de gauche à droite. Réservé aux textes sur une ligne.</summary>
    public bool Scramble { get; set; }
    private static readonly DependencyProperty SettledProperty = DependencyProperty.Register("Settled", typeof(double), typeof(TightText), new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender));
    private string _settledText = "";

    private List<string> _lines = [];
    private double _size;

    private char Shown(char c, int index, int length)
    {
        var settled = (double)GetValue(SettledProperty);
        if (settled >= 1 || index < settled * length || char.IsWhiteSpace(c) || c == '-') return c;
        return char.IsDigit(c) ? (char)('0' + Random.Shared.Next(10)) : (char)('A' + Random.Shared.Next(26));
    }

    private void Settle()
    {
        if (!Scramble || _settledText == Text || Text.Length == 0) return;
        _settledText = Text;
        if (Animated.Enabled) BeginAnimation(SettledProperty, new DoubleAnimation(0, 1, TimeSpan.FromSeconds(0.75)) { FillBehavior = FillBehavior.Stop });
    }

    private static ushort Glyph(char c) => Face.CharacterToGlyphMap.TryGetValue(char.IsWhiteSpace(c) ? ' ' : c, out var g) ? g : Face.CharacterToGlyphMap['?'];
    private double Width1(string s) => s.Sum(c => Face.AdvanceWidths[Glyph(c)] + Tracking); // pour une taille de 1

    protected override Size MeasureOverride(Size available)
    {
        if (string.IsNullOrEmpty(Text)) { _lines = []; return default; }
        Settle();
        _size = Size;
        if (Fit)
        {
            _lines = [Text];
            if (!double.IsInfinity(available.Width)) _size = Math.Min(Size, available.Width / Width1(Text));
        }
        else
        {
            _lines = [];
            foreach (var word in Text.Split(' '))
                if (_lines.Count > 0 && Width1(_lines[^1] + " " + word) * _size <= available.Width) _lines[^1] += " " + word;
                else _lines.Add(word);
        }
        return new Size(Math.Min(available.Width, _lines.Max(Width1) * _size), (Ascent + Descent + (_lines.Count - 1) * Leading) * _size);
    }

    protected override void OnRender(DrawingContext dc)
    {
        for (var i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            var glyphs = line.Select((c, n) => Glyph(Shown(c, n, line.Length))).ToArray();
            if (glyphs.Length == 0) continue;
            var origin = new Point(-0.04 * _size, (Ascent + i * Leading) * _size); // aligne l'encre, et non la chasse, sur la marge
            dc.DrawGlyphRun(Foreground, new GlyphRun(Face, 0, false, _size, (float)VisualTreeHelper.GetDpi(this).PixelsPerDip, glyphs, origin,
                line.Select(c => (Face.AdvanceWidths[Glyph(c)] + Tracking) * _size).ToArray(), null, null, null, null, null, null));
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);
    private sealed class Peer(TightText owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetNameCore() => owner.Text;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;
        protected override bool IsControlElementCore() => owner.IsVisible; // masqué = absent aussi pour les lecteurs d'écran
        protected override bool IsContentElementCore() => owner.IsVisible;
    }
}
