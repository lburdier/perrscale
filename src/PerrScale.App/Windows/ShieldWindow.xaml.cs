using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using PerrScale.Core.Protocol;

namespace PerrScale.App.Windows;

/// <summary>Écran principal (heure et commandes), écran secondaire, ou simple cache posé sur le bureau habituel.</summary>
public enum ShieldRole { Main, Side, Cover }

/// <summary>
/// Écran de verrouillage PerrScale, une fenêtre par écran. Elle ne se ferme pas d'elle-même : ni Alt+F4, ni clic.
/// Sur place, on peut la lever avec le mot de passe PerrScale, éteindre, ou passer à l'écran de connexion de Windows. Elle ressemble
/// à celui-ci mais dit toujours quel mot de passe elle attend : celui de Windows n'a rien à y faire.
/// </summary>
public partial class ShieldWindow : Window
{
    [DllImport("user32")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private readonly MonitorInfo _screen;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _confirm = new() { Interval = TimeSpan.FromSeconds(6) };
    private readonly string _shutdownNote, _detail;
    private bool _dismissed;
    private readonly ShieldRole _role;
    private readonly bool _update;
    private readonly DispatcherTimer _idle = new() { Interval = IdleDelay };
    private long _armedAt;
    private readonly DispatcherTimer _carousel = new();
    private ShieldProject[] _projects = [];
    private System.Windows.Media.Imaging.BitmapSource?[] _projectImages = [];
    private int _project = -1;

    /// <summary>Programme ouvert, montré par son icône.</summary>
    public sealed record AppTile(string Name, ImageSource? Icon)
    {
        public Visibility Placeholder => Icon is null ? Visibility.Visible : Visibility.Collapsed;
    }

    public event Action<string>? PasswordEntered;
    public event Action? ShutdownRequested;
    public event Action? LockRequested;

    /// <summary>Apparence de mise à jour affichée (vrai) ou retirée (faux) par la personne devant cet écran, ou faute d'activité.</summary>
    public event Action<bool>? CurtainChanged;

    /// <summary>Sans clic ni touche pendant ce temps, l'écran de mise à jour revient, comme le rideau de l'écran de verrouillage de Windows.</summary>
    public static readonly TimeSpan IdleDelay = TimeSpan.FromMinutes(1);

    /// <param name="screen">Écran à couvrir, en pixels.</param>
    /// <param name="reason">Pourquoi la session est verrouillée ; null si le verrouillage a été demandé sur place.</param>
    /// <param name="background">Image de fond ; null pour le fond de secours.</param>
    /// <param name="update">Commence par l'apparence d'une mise à jour de Windows.</param>
    public ShieldWindow(MonitorInfo screen, ShieldRole role, string? reason = null, string? background = null, bool update = false)
    {
        (_screen, _role, _update) = (screen, role, update);
        InitializeComponent();
        // Position approchée dès la création, pour naître sur le bon écran ; le rectangle exact est appliqué ensuite, en pixels.
        (Left, Top) = (screen.X / Scale, screen.Y / Scale);
        Wallpaper.Source = ShieldLook.Load(background, screen.Width);
        var main = role == ShieldRole.Main;
        MainPanel.Visibility = main ? Visibility.Visible : Visibility.Collapsed;
        SidePanel.Visibility = main ? Visibility.Collapsed : Visibility.Visible;
        if (role == ShieldRole.Cover) SideText.Text = "L'écran de verrouillage revient dans un instant.";
        Computer.Text = Environment.MachineName;
        if (main)
        {
            UserName.Text = ShieldLook.AccountName();
            if (ShieldLook.AccountPicture() is { } picture) Avatar.Fill = new ImageBrush(picture) { Stretch = Stretch.UniformToFill };
        }
        ShowNote(null);
        _shutdownNote = ShutdownNote.Text;
        Detail.Text = _detail = (reason is null ? "" : reason + " ") + "Les programmes restent ouverts, mais personne ne peut s'en servir ici.";

        _clock.Tick += (_, _) => Tick();
        _confirm.Tick += (_, _) => Disarm();
        _idle.Tick += (_, _) =>
        {
            if (!Password.IsEnabled) return; // mot de passe en cours de vérification, ou extinction
            SetCurtain(true);
            CurtainChanged?.Invoke(true);
        };
        if (update) { BuildSpinner(); Curtain.Visibility = Visibility.Visible; }
        Tick();
        _clock.Start();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(Place); // WPF vient de redimensionner la fenêtre : la remettre au rectangle de l'écran
        Loaded += (_, _) => { Place(); Wander(); };
        if (main) Activated += (_, _) => Password.Focus();
        Closed += (_, _) => { _clock.Stop(); _confirm.Stop(); _idle.Stop(); _carousel.Stop(); };
    }

    private static double Scale => Math.Max(1, System.Windows.Forms.Screen.PrimaryScreen is { } p ? p.Bounds.Width / SystemParameters.PrimaryScreenWidth : 1);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)!.AddHook(RefuseCommands);
        Place();
    }

    /// <summary>Réduire, déplacer, fermer, ouvrir le menu de la fenêtre : aucune de ces demandes n'est suivie, d'où qu'elle vienne.</summary>
    private static nint RefuseCommands(nint window, int message, nint w, nint l, ref bool handled)
    {
        const int systemCommand = 0x112;
        if (message == systemCommand) handled = true;
        return 0;
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState != WindowState.Normal) { WindowState = WindowState.Normal; Place(); }
    }

    private void Place()
    {
        const nint topmost = -1;
        const uint noActivate = 0x0010;
        if (new WindowInteropHelper(this).Handle is var handle and not 0) SetWindowPos(handle, topmost, _screen.X, _screen.Y, _screen.Width, _screen.Height, noActivate);
    }

    private void Tick()
    {
        var now = DateTime.Now;
        var time = now.ToString("HH:mm", French);
        if (Clock.Text != time) Clock.Text = time;
        Date.Text = now.ToString("dddd d MMMM", French);
        if (_update) UpdatePercent.Text = $"{UpdateProgress}\u00A0% effectué";
    }

    // ---------------------------------------------------------------- ajouts

    /// <summary>Tâches à faire et projets qui défilent, si l'utilisateur les a choisis.</summary>
    public void ShowExtras(ShieldExtras extras)
    {
        if (_role == ShieldRole.Cover) return;
        if (extras is { ShowTasks: true, Tasks.Length: > 0 })
        {
            const int shown = 6;
            var more = extras.Tasks.Length - shown;
            TasksList.ItemsSource = extras.Tasks.Take(shown).Select((t, i) => new { Index = $"[{i + 1:00}]", Text = t }).ToArray();
            TasksMore.Text = more > 1 ? $"et {more} autres" : "et 1 autre";
            TasksMore.Visibility = more > 0 ? Visibility.Visible : Visibility.Collapsed;
            TasksCard.Visibility = Visibility.Visible;
        }
        if (extras is { ShowProjects: true, Projects.Length: > 0 })
        {
            _projects = extras.Projects;
            _projectImages = [.. _projects.Select(p => ShieldLook.Load(p.Image, 760))];
            _carousel.Interval = TimeSpan.FromSeconds(extras.ProjectSeconds);
            ProjectDots.Children.Clear();
            if (_projects.Length > 1)
                foreach (var _ in _projects)
                {
                    var step = new Grid { Height = 2, Margin = new Thickness(0, 0, 6, 0) };
                    step.Children.Add(new Rectangle { Fill = (Brush)FindResource("Line") });
                    step.Children.Add(new Rectangle { Fill = (Brush)FindResource("Ink"), RenderTransform = new ScaleTransform(0, 1) });
                    ProjectDots.Children.Add(step);
                }
            ProjectDots.Visibility = _projects.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            ProjectsCard.Visibility = Visibility.Visible;
            NextProject(animate: false);
            if (_projects.Length > 1)
            {
                _carousel.Interval = TimeSpan.FromSeconds(extras.ProjectSeconds);
                _carousel.Tick += (_, _) => NextProject(animate: true);
                _carousel.Start();
            }
        }
    }

    /// <summary>Icônes des programmes ouverts dans la session, rafraîchies pendant que l'écran est affiché.</summary>
    public void ShowApps(IReadOnlyList<AppTile> apps)
    {
        if (_role == ShieldRole.Cover) return;
        AppsList.ItemsSource = apps;
        AppsPanel.Visibility = apps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void NextProject(bool animate)
    {
        _project = (_project + 1) % _projects.Length;
        void Fill()
        {
            var (project, image) = (_projects[_project], _projectImages[_project]);
            ProjectImage.Background = image is null ? null : new ImageBrush(image) { Stretch = Stretch.UniformToFill };
            ProjectImage.Visibility = image is null ? Visibility.Collapsed : Visibility.Visible;
            ProjectTitle.Text = project.Title;
            ProjectText.Text = project.Text ?? "";
            ProjectText.Visibility = project.Text is null ? Visibility.Collapsed : Visibility.Visible;
            for (var i = 0; i < ProjectDots.Children.Count; i++)
            {
                var fill = (ScaleTransform)((Grid)ProjectDots.Children[i]).Children[1].RenderTransform;
                fill.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                fill.ScaleX = i < _project ? 1 : 0;
                // Le segment du projet affiché se remplit pendant qu'il reste à l'écran, comme sur le carrousel du site.
                if (i == _project) fill.BeginAnimation(ScaleTransform.ScaleXProperty, Animated.Enabled ? new DoubleAnimation(0, 1, _carousel.Interval) : new DoubleAnimation(1, TimeSpan.Zero));
            }
        }
        if (!animate || !Animated.Enabled) { Fill(); return; }
        // Glisse un peu vers la gauche en s'effaçant, puis le suivant arrive de la droite.
        var outgoing = TimeSpan.FromMilliseconds(320);
        var leave = new DoubleAnimation(0, outgoing) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        leave.Completed += (_, _) =>
        {
            Fill();
            var incoming = TimeSpan.FromMilliseconds(520);
            ProjectFace.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, incoming) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            ProjectSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(22, 0, incoming) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        };
        ProjectSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-22, outgoing) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } });
        ProjectFace.BeginAnimation(OpacityProperty, leave);
    }

    // ---------------------------------------------------------------- apparence de mise à jour

    private static readonly long UpdateSince = Environment.TickCount64;
    private static readonly int UpdateFirst = Random.Shared.Next(9, 34);

    /// <summary>Avance d'un point toutes les 45 secondes environ, sans jamais finir. Le même sur tous les écrans.</summary>
    private static int UpdateProgress => (int)Math.Min(97, UpdateFirst + (Environment.TickCount64 - UpdateSince) / 45_000);

    public bool CurtainShown => Curtain.Visibility == Visibility.Visible;

    /// <summary>Affiche ou retire l'apparence de mise à jour, sans prévenir les autres écrans.</summary>
    public void SetCurtain(bool shown)
    {
        if (!_update || shown == CurtainShown) return;
        Curtain.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (_role != ShieldRole.Main) return;
        if (shown)
        {
            _idle.Stop();
            Password.Clear(); // un mot de passe à moitié tapé ne reste pas derrière
            ShowNote(null);
            Disarm();
        }
        else
        {
            _idle.Start();
            Password.Focus();
        }
    }

    private void Lift()
    {
        if (!CurtainShown || _role == ShieldRole.Cover) return;
        SetCurtain(false);
        CurtainChanged?.Invoke(false);
    }

    private void OnCurtainClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        Lift();
    }

    private void StillHere() { if (_idle.IsEnabled) { _idle.Stop(); _idle.Start(); } }
    protected override void OnPreviewMouseDown(MouseButtonEventArgs e) { StillHere(); base.OnPreviewMouseDown(e); }
    protected override void OnPreviewMouseMove(MouseEventArgs e) { StillHere(); base.OnPreviewMouseMove(e); }

    /// <summary>
    /// Les points de chargement de Windows : chacun part en bas à gauche un peu après le précédent, file vers le haut, ralentit en bas,
    /// repart, fait un second tour, puis tous se rejoignent et s'effacent ensemble avant de recommencer.
    /// </summary>
    private void BuildSpinner()
    {
        const double size = 56, dot = 6.5;
        const int count = 5;
        var period = TimeSpan.FromSeconds(5.5);
        static KeyTime At(double share) => KeyTime.FromPercent(share);
        var easeOut = new KeySpline(0, 0, 0.58, 1);
        var easeInOut = new KeySpline(0.42, 0, 0.58, 1);
        for (var i = 0; i < count; i++)
        {
            var turn = new RotateTransform(225, dot / 2, size / 2);
            var point = new Ellipse { Width = dot, Height = dot, Fill = Brushes.White, RenderTransform = turn };
            Canvas.SetLeft(point, (size - dot) / 2);
            Spinner.Children.Add(point);
            if (!Animated.Enabled) { turn.Angle = 225 + i * 22; continue; } // animations désactivées dans Windows : points immobiles
            point.Opacity = 0;
            var begin = TimeSpan.FromMilliseconds(i * 240);
            var angle = new DoubleAnimationUsingKeyFrames { Duration = period, RepeatBehavior = RepeatBehavior.Forever, BeginTime = begin };
            angle.KeyFrames.Add(new DiscreteDoubleKeyFrame(225, At(0)));
            angle.KeyFrames.Add(new SplineDoubleKeyFrame(345, At(0.07), easeOut));      // départ rapide
            angle.KeyFrames.Add(new LinearDoubleKeyFrame(455, At(0.30)));                // lent, en bas
            angle.KeyFrames.Add(new SplineDoubleKeyFrame(690, At(0.39), easeInOut));    // second élan
            angle.KeyFrames.Add(new LinearDoubleKeyFrame(815, At(0.70)));                // lent de nouveau
            angle.KeyFrames.Add(new SplineDoubleKeyFrame(945, At(0.75), easeOut));      // rejoint les autres
            angle.KeyFrames.Add(new DiscreteDoubleKeyFrame(945, At(1)));
            var opacity = new DoubleAnimationUsingKeyFrames { Duration = period, RepeatBehavior = RepeatBehavior.Forever, BeginTime = begin };
            opacity.KeyFrames.Add(new DiscreteDoubleKeyFrame(1, At(0)));
            opacity.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, At(0.76)));
            opacity.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, At(1)));
            angle.Freeze();
            opacity.Freeze();
            turn.BeginAnimation(RotateTransform.AngleProperty, angle);
            point.BeginAnimation(OpacityProperty, opacity);
        }
    }

    /// <summary>L'image reste affichée des heures : elle se déplace lentement, pour ne pas marquer les écrans.</summary>
    private void Wander()
    {
        if (!Animated.Enabled) return;
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        DriftShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-18, 18, TimeSpan.FromSeconds(140)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease });
        DriftShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-10, 10, TimeSpan.FromSeconds(95)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease });
    }

    // ---------------------------------------------------------------- mot de passe

    private void ShowNote(string? problem)
    {
        PasswordNote.Text = problem ?? (System.Windows.Input.Keyboard.IsKeyToggled(System.Windows.Input.Key.CapsLock)
            ? "Verr. maj est activé." : "Celui choisi dans PerrScale sur cet ordinateur, pas celui de Windows.");
        PasswordNote.FontWeight = problem is null ? FontWeights.Normal : FontWeights.SemiBold;
        PasswordNote.Foreground = (Brush)FindResource(problem is null ? "Muted" : "Bad");
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        Hint.Visibility = Password.SecurePassword.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (Password.SecurePassword.Length > 0) ShowNote(null);
    }

    private void OnPasswordKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter) OnSignIn(sender, e);
        else if (e.Key == System.Windows.Input.Key.CapsLock) ShowNote(null);
    }

    private void OnNoMenu(object sender, ContextMenuEventArgs e) => e.Handled = true;

    private void OnSignIn(object sender, RoutedEventArgs e)
    {
        Disarm();
        if (Password.Password is { Length: > 0 } password) PasswordEntered?.Invoke(password);
    }

    public void PasswordRefused(string problem)
    {
        Password.Clear();
        ShowNote(problem);
        Password.Focus();
    }

    // ---------------------------------------------------------------- commandes

    private bool Armed => _confirm.IsEnabled;

    private void Disarm()
    {
        _confirm.Stop();
        ShutdownTitle.Text = "éteindre l'ordinateur";
        ShutdownNote.Text = _shutdownNote;
        ShutdownButton.ClearValue(BackgroundProperty);
    }

    private void OnShutdown(object sender, RoutedEventArgs e)
    {
        if (Armed)
        {
            if (Environment.TickCount64 - _armedAt < 800) return; // un double-clic n'est pas une confirmation
            Disarm();
            ShutdownRequested?.Invoke();
            return;
        }
        // Un clic de trop ne doit pas éteindre : la commande se confirme par un second clic.
        ShutdownTitle.Text = "confirmer l'extinction";
        ShutdownNote.Text = "Cliquez encore une fois. Le travail non enregistré sera perdu.";
        ShutdownButton.Background = (Brush)FindResource("Bad");
        _armedAt = Environment.TickCount64;
        _confirm.Start();
    }

    /// <summary>Une touche maintenue répète son appui : elle confirmerait toute seule l'extinction.</summary>
    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        StillHere();
        if (CurtainShown && e.Key is not (Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.System or Key.CapsLock or Key.NumLock))
        {
            // Comme le rideau de Windows : Entrée ou Espace ne font que l'ouvrir ; un caractère, lui, va déjà dans le mot de passe.
            var only = e.Key is Key.Enter or Key.Space;
            Lift();
            if (only) { e.Handled = true; return; }
        }
        var commands = e.Key is System.Windows.Input.Key.Enter or System.Windows.Input.Key.Space;
        e.Handled = e.IsRepeat && commands && !Password.IsKeyboardFocusWithin;
        // Après un clic sur un bouton, taper écrit quand même dans le champ. Tab et les flèches servent à passer d'un bouton à l'autre.
        if (!commands && MainPanel.IsVisible && !Password.IsKeyboardFocusWithin
            && e.Key is not (System.Windows.Input.Key.Tab or >= System.Windows.Input.Key.End and <= System.Windows.Input.Key.Down or >= System.Windows.Input.Key.LeftShift and <= System.Windows.Input.Key.RightAlt or System.Windows.Input.Key.System))
            Password.Focus();
        base.OnPreviewKeyDown(e);
    }

    private void OnLock(object sender, RoutedEventArgs e) { Disarm(); LockRequested?.Invoke(); }

    /// <summary>Remplace l'explication, par exemple pendant l'extinction ; null rétablit le texte d'origine.</summary>
    public void Say(string? text, bool problem = false)
    {
        Detail.Text = text ?? _detail;
        Detail.FontWeight = problem ? FontWeights.SemiBold : FontWeights.Normal;
        Detail.Foreground = (Brush)FindResource(problem ? "Bad" : "Muted");
    }

    public void SetBusy(bool busy)
    {
        Password.IsEnabled = SignInButton.IsEnabled = ShutdownButton.IsEnabled = LockButton.IsEnabled = !busy;
        if (!busy && MainPanel.IsVisible) Password.Focus(); // un champ désactivé perd le clavier
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = !_dismissed;
        base.OnClosing(e);
    }

    /// <summary>Seule façon de fermer la fenêtre.</summary>
    public void Dismiss()
    {
        _dismissed = true;
        Close();
    }
}
