using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using PerrScale.App.Windows;
using PerrScale.Core.Monitoring;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;
using PerrScale.Core.Signaling;
using PerrScale.Desktop;

namespace PerrScale.App;

/// <summary>
/// Écran de verrouillage PerrScale, côté application : le demande, le lève, et tient le bureau habituel recouvert et sourd
/// pendant ce temps, au cas où Windows le réafficherait un instant (après Ctrl+Alt+Suppr, par exemple).
/// </summary>
public sealed class ShieldCenter
{
    private readonly AppCore _core;
    private readonly ScreenShield _shield;
    private readonly AttemptLimiter _attempts = new();
    private ShieldConsentWindow? _consent;
    private readonly List<ShieldWindow> _covers = [];
    private readonly DispatcherTimer _recovery = new() { Interval = TimeSpan.FromSeconds(2) };
    private InputBlock? _block;
    private string? _reason;
    private bool _update;
    private long _watchFrom = long.MaxValue;
    private int _reacting;

    public ShieldCenter(AppCore core)
    {
        _core = core;
        _shield = new ScreenShield { CheckPassword = CheckAsync };
        ActivityWatch.Shared.Used += OnPhysicalInput;
        _shield.InputUsed += ActivityWatch.Shared.RecordShielded;
        _shield.Ended += end => _core.OnUi(() => OnEnded(end));
        _recovery.Tick += async (_, _) => await RecoverAsync();
        SystemEvents.DisplaySettingsChanged += (_, _) => _core.OnUi(() => { if (_covers.Count > 0) CoverScreens(); });
    }

    public bool IsActive => _shield.IsActive;

    /// <summary>Dernier refus, à montrer à la personne qui a demandé le verrouillage sur place.</summary>
    public string? Error { get; private set; }

    /// <summary>Affiche ou lève l'écran. Attend son affichage : à appeler hors du fil de l'interface. Renvoie un message en cas d'échec.</summary>
    /// <param name="by">Nom de l'appareil distant qui le demande ; null sur place.</param>
    /// <param name="style">Apparence voulue ; par défaut, celle choisie sur cet ordinateur.</param>
    public string? Set(bool on, string? by, ShieldStyle style = ShieldStyle.Default)
    {
        if (!on)
        {
            Application.Current?.Dispatcher.Invoke(() => { _recovery.Stop(); Uncover(); }); // d'abord : le bureau habituel réapparaît sans cache
            _shield.Lower();
            return null;
        }
        if (_shield.IsActive) return null;
        if (!_core.HostConfig.Current.ShieldReady)
        {
            _core.OnUi(() => AskConsent(by, style: style));
            return $"{Environment.MachineName} n'a pas encore accepté ce mode. Une demande vient de s'afficher sur son écran : dès qu'elle est acceptée, il se verrouille.";
        }
        return Raise(by is null ? null : $"À la demande de « {by} », depuis un autre ordinateur.", style switch { ShieldStyle.Lock => false, ShieldStyle.Update => true, _ => _core.Settings.ShieldAsUpdate });
    }

    // ---------------------------------------------------------------- garde du clavier et de la souris

    /// <summary>
    /// Vrai : le premier contact avec le clavier ou la souris physiques affiche l'écran de verrouillage. La garde reste active après une
    /// levée à distance, et s'arrête quand quelqu'un prouve sur place qu'il a le droit d'être là : mot de passe PerrScale ou Windows.
    /// </summary>
    public bool Watching => Volatile.Read(ref _watchFrom) != long.MaxValue;

    /// <summary>La garde activée sur place laisse ce délai pour lâcher la souris et s'éloigner.</summary>
    public static readonly TimeSpan LocalDelay = TimeSpan.FromSeconds(10);

    /// <param name="by">Nom de l'appareil distant qui le demande ; null sur place.</param>
    public string? Watch(bool on, string? by)
    {
        if (on && ScreenShield.Obstacle is { } obstacle) return obstacle;
        if (on && !_core.HostConfig.Current.ShieldReady)
        {
            _core.OnUi(() => AskConsent(by, andLock: false));
            return $"{Environment.MachineName} n'a pas encore accepté l'écran de verrouillage. Une demande vient de s'afficher sur son écran : acceptez-la, puis activez de nouveau la garde.";
        }
        Volatile.Write(ref _watchFrom, !on ? long.MaxValue : Environment.TickCount64 + (by is null ? (long)LocalDelay.TotalMilliseconds : 0));
        _core.OnUi(() => { Publish(); _core.Notify(); });
        return null;
    }

    private void OnPhysicalInput(InputKind kind, string? device)
    {
        if (Environment.TickCount64 < Volatile.Read(ref _watchFrom) || _shield.IsActive || Interlocked.Exchange(ref _reacting, 1) != 0) return;
        _core.OnUi(async () =>
        {
            try
            {
                if (_shield.IsActive || !Watching || ScreenShield.InputDesktopName() != "Default") return;
                _update = _core.Settings.ShieldAsUpdate;
                Cover(); // tout de suite : l'écran de verrouillage, lui, met jusqu'à quelques secondes à démarrer
                var what = kind == InputKind.Keyboard ? "le clavier" : "la souris";
                _core.Audit.Write("Garde déclenchée", detail: $"quelqu'un a utilisé {what}" + (device is null ? "" : $" ({device})"));
                if (await Task.Run(() => Raise($"Verrouillée automatiquement : quelqu'un a utilisé {what} de cet ordinateur.", _update)) is null) return;
                // L'écran n'a pas pu s'afficher : verrouiller par Windows plutôt que de rendre la session.
                _shield.LockWindows();
                _recovery.Start();
            }
            finally { Volatile.Write(ref _reacting, 0); }
        });
    }

    /// <summary>
    /// L'ordinateur à verrouiller doit avoir accepté ce mode, et le mot de passe qui le lève sur place : sans cela, quelqu'un pourrait
    /// être enfermé dehors par un contrôleur distant.
    /// </summary>
    /// <param name="andLock">Verrouille dès l'accord donné, si la demande vient d'un autre ordinateur.</param>
    public void AskConsent(string? by, bool andLock = true, ShieldStyle style = ShieldStyle.Default)
    {
        if (_consent is { } open) { Ui.BringToFront(open); return; }
        _consent = new ShieldConsentWindow(_core, by, andLock);
        _consent.Closed += async (_, _) =>
        {
            var accepted = _consent!.Accepted;
            _consent = null;
            if (!accepted) return;
            _core.Audit.Write("Écran de verrouillage PerrScale accepté par cet ordinateur", detail: by is null ? null : $"demandé par {by}");
            if (by is not null && andLock) await Task.Run(() => Set(true, by, style));
        };
        Ui.BringToFront(_consent);
    }

    public void Refuse()
    {
        Watch(false, null);
        _core.HostConfig.Update(c => c with { ShieldAccepted = false, ShieldPassword = null });
        _core.Audit.Write("Écran de verrouillage PerrScale refusé par cet ordinateur");
    }

    /// <summary>Mot de passe saisi sur l'écran de verrouillage. Après cinq erreurs, l'attente augmente à chaque essai.</summary>
    private async Task<string?> CheckAsync(string password)
    {
        const string key = "verrou";
        if (_attempts.RetryAfter(key) is var wait && wait > TimeSpan.Zero)
            return wait.TotalSeconds < 90 ? $"Trop d'essais. Réessayez dans {Math.Ceiling(wait.TotalSeconds)} secondes." : $"Trop d'essais. Réessayez dans {Math.Ceiling(wait.TotalMinutes)} minutes.";
        if (_core.HostConfig.Current.ShieldVerifier is { } verifier && await Task.Run(() => verifier.Matches(password))) { _attempts.Succeeded(key); return null; }
        _attempts.Failed(key);
        _core.Audit.Write("Mot de passe refusé sur l'écran de verrouillage");
        return "Mot de passe incorrect. Saisissez celui de PerrScale, pas celui de Windows.";
    }

    /// <param name="reason">Phrase affichée sur l'écran ; null pour un verrouillage demandé sur place.</param>
    private string? Raise(string? reason, bool update)
    {
        var extras = ShieldExtras.Hand(_core.Paths, _core.Settings.ShieldExtras);
        string? error;
        try { error = _shield.Raise(_reason = reason, ShieldLook.Background(_core.Paths), _update = update, extras); }
        finally { if (extras is not null) try { File.Delete(extras); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } } // déjà lu par l'écran
        _core.OnUi(() =>
        {
            Error = error;
            if (error is null)
            {
                if (_shield.IsActive) Cover(); // déjà terminé : un cache posé maintenant ne serait plus jamais retiré
                Publish();
                _core.Audit.Write("Écran de verrouillage PerrScale affiché", detail: (reason ?? "demandé sur place") + (update ? " Apparence : mise à jour de Windows." : ""));
            }
            _core.Notify();
        });
        return error;
    }

    private void Cover()
    {
        if (_covers.Count == 0) CoverScreens();
        _block ??= new InputBlock(everything: true);
    }

    private void CoverScreens()
    {
        var old = _covers.ToArray();
        _covers.Clear();
        foreach (var screen in Monitors.Enumerate())
        {
            var cover = new ShieldWindow(screen, ShieldRole.Cover, background: ShieldLook.Background(_core.Paths), update: _update) { ShowActivated = false };
            cover.Show();
            _covers.Add(cover);
        }
        foreach (var cover in old) cover.Dismiss(); // après coup : le bureau n'est découvert à aucun moment
    }

    private void Uncover()
    {
        _block?.Dispose();
        _block = null;
        foreach (var cover in _covers) cover.Dismiss();
        _covers.Clear();
    }

    /// <summary>Les appareils de confiance voient, même sans session ouverte, que cet ordinateur est sous garde ou verrouillé.</summary>
    private void Publish() => _ = _core.Host.SetGuardAsync((Watching ? PresenceGuard.Watching : 0) | (_shield.IsActive ? PresenceGuard.Shielded : 0));

    private void OnEnded(ShieldEnd end)
    {
        Publish();
        if (end == ShieldEnd.Failed)
        {
            // La session vient d'être verrouillée par Windows. Le cache reste posé jusqu'à ce qu'elle soit rouverte.
            _core.Audit.Write("Écran de verrouillage PerrScale interrompu", detail: "session verrouillée par Windows");
            _recovery.Start();
        }
        else
        {
            Uncover();
            if (end is ShieldEnd.Password or ShieldEnd.WindowsSignIn) Watch(false, null); // la personne sur place a prouvé son droit
            _core.Audit.Write("Écran de verrouillage PerrScale levé", detail: end switch { ShieldEnd.WindowsSignIn => "sur place, en rouvrant la session Windows", ShieldEnd.Password => "sur place, avec le mot de passe PerrScale", _ => "à distance" });
        }
        _core.Notify();
    }

    /// <summary>
    /// Après un arrêt anormal : si Windows n'a pas verrouillé la session (interdit par une stratégie, par exemple), l'écran est réaffiché.
    /// Le cache et le blocage des entrées restent en place entre-temps : la session n'est jamais rendue à quelqu'un qui n'a rien prouvé.
    /// </summary>
    private async Task RecoverAsync()
    {
        _recovery.Stop();
        if (_shield.IsActive || _covers.Count == 0 || ScreenShield.InputDesktopName() != "Default") return;
        var (reason, update) = (_reason, _update);
        if (await Task.Run(() => Raise(reason, update)) is not null && _covers.Count > 0) _recovery.Start();
    }

    /// <summary>La session Windows vient d'être rouverte : un cache resté après un arrêt anormal n'a plus de raison d'être.</summary>
    public void OnWindowsUnlocked()
    {
        Watch(false, null);
        if (_shield.IsActive) return; // l'écran se retire de lui-même, et le cache avec lui
        _recovery.Stop();
        Uncover();
    }
}

/// <summary>Le processus de l'écran de verrouillage, lancé par PerrScale sur son bureau séparé.</summary>
internal static class ShieldScreen
{
    /// <param name="args"><c>--shield</c>, numéro du processus PerrScale, identifiant des signaux, raison du verrouillage et image de fond en base 64 (ou « - »), « maj » pour l'apparence de mise à jour, puis le fichier de ce qu'il montre en plus (base 64 ou « - »).</param>
    public static int Run(App app, string[] args)
    {
        // Lancé à la main, il se trouverait sur le bureau habituel : il n'y a rien à y verrouiller de cette façon.
        if (!ScreenShield.OnShieldDesktop || !int.TryParse(args[1], out var ownerId)) return (int)ShieldEnd.Failed;
        static string? Decoded(string text)
        {
            try { return text == "-" ? null : Encoding.UTF8.GetString(Convert.FromBase64String(text)); } catch (FormatException) { return null; }
        }
        var (reason, background, update) = (Decoded(args[3]), Decoded(args[4]), args[5] == ScreenShield.UpdateLook);
        var extras = ShieldExtras.Read(Decoded(args[6]));

        EventWaitHandle lift, ready;
        Process owner;
        ShieldLink link;
        try
        {
            lift = EventWaitHandle.OpenExisting(@"Local\PerrScale.Verrou.Lever." + args[2]);
            ready = EventWaitHandle.OpenExisting(@"Local\PerrScale.Verrou.Pret." + args[2]);
            owner = Process.GetProcessById(ownerId);
            link = ShieldLink.Connect(args[2]);
        }
        catch (Exception e) when (e is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or ArgumentException or IOException or System.TimeoutException) { return (int)ShieldEnd.Failed; }

        App.ApplyTheme(ThemeChoice.Dark);
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        using var awake = new KeepAwake(display: true); // ni veille ni écran de veille : ils verrouilleraient Windows, que seul un mot de passe rouvre
        using var connection = link;
        using var block = new InputBlock(everything: false);
        using var physical = new PhysicalInput((kind, name) => link.Report(kind, name));
        using var shortcuts = AccessibilityShortcuts.Suspend();

        var windows = new List<ShieldWindow>();
        var end = ShieldEnd.Failed;
        var finished = false;
        var orphan = false;
        ShieldGuard? guard = null;
        MonitorInfo[] screens = [];

        void Finish(ShieldEnd how) => app.Dispatcher.BeginInvoke(() =>
        {
            if (finished) return;
            (finished, end) = (true, how);
            guard?.Dispose();
            ScreenShield.ReturnToDefault();
            app.Shutdown();
        });

        ShieldWindow Main() => windows[0];
        (string Text, bool Problem)? said = null; // à redire si les fenêtres sont refaites après un changement d'écran
        var busy = false;

        var curtain = update; // apparence de mise à jour affichée, sur tous les écrans à la fois
        void Curtain(bool shown) { curtain = shown; foreach (var w in windows) w.SetCurtain(shown); }
        void Say(string text, bool problem = false) { said = (text, problem); Main().Say(text, problem); if (problem) Curtain(false); }
        void SetBusy(bool value) { busy = value; Main().SetBusy(value); }

        void LockWindows()
        {
            const string refused = "Windows a refusé de verrouiller la session. L'écran PerrScale continue de la protéger. Pour changer d'utilisateur, faites Ctrl+Alt+Suppr.";
            try { PowerControl.Execute(PowerAction.Lock); }
            catch (System.ComponentModel.Win32Exception) { Say(refused, problem: true); return; }
            // Windows accepte la demande avant de l'exécuter : vérifier qu'il l'a bien fait.
            var check = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            check.Tick += (_, _) => { check.Stop(); if (!finished && !WindowsLock.IsActive()) Say(refused, problem: true); };
            check.Start();
        }

        void Shutdown()
        {
            SetBusy(true);
            Say("Extinction de l'ordinateur…");
            try { PowerControl.Execute(PowerAction.Shutdown); }
            catch (System.ComponentModel.Win32Exception x) { SetBusy(false); Say("Windows a refusé d'éteindre : " + x.Message, problem: true); }
        }

        async void SignIn(string password)
        {
            if (busy || finished) return;
            SetBusy(true);
            string? refusal;
            try { refusal = orphan ? "PerrScale s'est arrêté : ce mot de passe ne peut plus être vérifié." : await link.CheckAsync(password); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or FormatException) { refusal = "PerrScale ne répond plus : ce mot de passe ne peut pas être vérifié."; }
            if (refusal is null) { Finish(ShieldEnd.Password); return; }
            SetBusy(false);
            Main().PasswordRefused(refusal);
        }

        // PerrScale s'est arrêté : plus personne ne peut lever l'écran à distance. Il reste affiché et la session est verrouillée
        // par Windows ; l'écran ne s'en va qu'une fois la session rouverte, avec l'authentification de Windows.
        void Orphaned() => app.Dispatcher.BeginInvoke(() =>
        {
            if (finished || orphan) return;
            orphan = true;
            Say("PerrScale s'est arrêté sur cet ordinateur : cet écran ne peut plus être levé à distance, ni avec son mot de passe. Pour reprendre, verrouillez la session Windows puis rouvrez-la avec son mot de passe.");
            LockWindows();
        });

        // Programmes ouverts sur le bureau habituel, relevés depuis celui de l'écran de verrouillage.
        IReadOnlyList<ShieldWindow.AppTile> apps = [];
        var icons = new Dictionary<string, System.Windows.Media.ImageSource?>(StringComparer.OrdinalIgnoreCase);
        var listing = false;
        async void ListApps()
        {
            if (listing || finished) return;
            listing = true;
            try
            {
                var found = await Task.Run(() => OpenApps.List("Default"));
                app.Dispatcher.Invoke(() => // le premier relevé peut finir avant que l'interface tourne, hors de son fil
                {
                    apps = [.. found.Select(a => new ShieldWindow.AppTile(a.Name, icons.TryGetValue(a.Path, out var icon) ? icon : icons[a.Path] = AppIcon.Load(a.Path)))];
                    foreach (var w in windows) w.ShowApps(apps);
                });
            }
            finally { listing = false; }
        }

        void Layout()
        {
            var found = Monitors.Enumerate();
            if (found.Length == 0 || found.SequenceEqual(screens)) return; // plus aucun écran : garder les fenêtres pour son retour
            screens = found;
            var old = windows.ToArray();
            windows.Clear();
            foreach (var screen in screens.OrderByDescending(s => s.Primary))
            {
                var w = new ShieldWindow(screen, windows.Count == 0 ? ShieldRole.Main : ShieldRole.Side, reason, background, update);
                if (extras is not null) { w.ShowExtras(extras); if (extras.ShowApps) w.ShowApps(apps); }
                w.CurtainChanged += shown =>
                {
                    Curtain(shown);
                    if (!shown) Main().Activate(); // un clic sur un écran secondaire mène au champ du mot de passe
                };
                if (windows.Count == 0) { w.PasswordEntered += SignIn; w.ShutdownRequested += Shutdown; w.LockRequested += LockWindows; w.ContentRendered += (_, _) => Reveal(); }
                else w.Activated += (_, _) => Main().Activate(); // le clavier reste au champ du mot de passe, où qu'on clique
                windows.Add(w);
            }
            if (said is { } last) Main().Say(last.Text, last.Problem);
            Main().SetBusy(busy);
            if (!curtain) foreach (var w in windows) w.SetCurtain(false);
            foreach (var w in windows.AsEnumerable().Reverse()) w.Show(); // l'écran principal en dernier : c'est lui qui reçoit le clavier
            Main().Activate();
            foreach (var w in old) w.Dismiss();
        }

        // Prêt une fois l'image dessinée : le bureau de verrouillage n'est jamais montré vide.
        void Reveal()
        {
            if (guard is not null || finished) return;
            if (!ScreenShield.TakeInput()) { Finish(ShieldEnd.Failed); return; } // Windows vient d'afficher son propre écran protégé : rien à verrouiller de plus
            guard = new ShieldGuard(intrusion: () => app.Dispatcher.BeginInvoke(() =>
            {
                if (finished) return;
                Say("Un programme a tenté de s'ouvrir par-dessus cet écran. La session est verrouillée par Windows.", problem: true);
                LockWindows();
            }));
            ready.Set();
        }

        Layout();
        // Relevé plutôt qu'annonce : Windows ne prévient pas toujours les programmes d'un autre bureau qu'un écran a changé.
        var watch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        watch.Tick += (_, _) => { if (!finished) Layout(); };
        watch.Start();
        if (extras is { ShowApps: true })
        {
            ListApps();
            var appsWatch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            appsWatch.Tick += (_, _) => ListApps();
            appsWatch.Start();
        }

        SystemEvents.SessionSwitch += (_, e) => { if (e.Reason == SessionSwitchReason.SessionUnlock) Finish(ShieldEnd.WindowsSignIn); };
        ThreadPool.RegisterWaitForSingleObject(lift, (_, _) => Finish(ShieldEnd.Lifted), null, Timeout.Infinite, true);
        owner.EnableRaisingEvents = true;
        owner.Exited += (_, _) => Orphaned();
        if (owner.HasExited) Orphaned();

        app.Run();
        return (int)end;
    }
}
