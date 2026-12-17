using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PerrScale.Client;
using PerrScale.Core.Identity;
using PerrScale.Core.Monitoring;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;
using PerrScale.Core.Signaling;
using PerrScale.Core.Transport;
using PerrScale.Desktop;

namespace PerrScale.App.Windows;

/// <summary>Fenêtre de contrôle d'un ordinateur distant.</summary>
public partial class ViewerWindow : Window, ICredentialPrompt
{
    private readonly AppCore _core;
    private readonly RemoteSession _session;
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private KeyboardHook? _keyboard;
    private ClipboardSync? _clipboard;
    private FilesWindow? _files;
    private RenderWindow? _render;
    private ActivityWindow? _activityWindow;
    private ActivityReport? _activity;
    private Dictionary<string, ScreenState> _screenPower = [];
    private ScreenInfo? _screens;
    private readonly DispatcherTimer _activityTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private TimeSpan _activityOffset;
    private WriteableBitmap? _bitmap;
    private RemoteImage? _shown;
    private TaskCompletionSource<PasswordAnswer?>? _passwordAnswer;
    private TaskCompletionSource<string?>? _mfaAnswer;
    private CursorShapeMessage? _cursorShape;
    private string? _stickyNotice;
    private bool _menuOpen, _fullScreen, _closed;
    private string? _code;
    private bool _canUnlock, _unlockOnArrival, _shielded;
    private int _unlockAttempt;
    private (string Secret, bool Keep, bool Saved)? _unlocking;
    private WindowState _beforeFullScreen;

    public ViewerWindow(AppCore core, string id, string? code = null, bool unlock = false)
    {
        (_core, TargetId, _code, _unlockOnArrival) = (core, id, code, unlock);
        InitializeComponent();
        App.ThemeTitleBar(this);
        var saved = Saved;
        DisplayName = saved?.Name ?? DeviceId.Format(id);
        Title = $"{DisplayName} - PerrScale";
        _noticeTimer.Tick += (_, _) => ShowSticky();

        _session = new RemoteSession(core.Identity, ct => core.Signaling?.ConnectAsync(id, ct) ?? throw new SignalingException("Aucun serveur configuré."),
            id, saved?.PublicKey, core.Settings.DeviceName, this) { Render = RenderAsync };
        _session.StateChanged += (state, message) => Ui(() => OnState(state, message));
        _session.Authenticated += (access, key) => Ui(() => OnAuthenticated(access, key));
        _session.ScreenChanged += s => Ui(() => OnScreens(s));
        _session.DesktopStateChanged += s => Ui(() => OnDesktopState(s));
        _session.CursorShapeChanged += s => Ui(() => OnCursorShape(s));
        _session.CursorMoved += (x, y) => Ui(() => OnCursorMoved(x, y));
        _session.ClipboardReceived += c => _clipboard?.Set(c);
        _session.PowerCompleted += r => Ui(() => { if (!r.Ok) ShowNotice(r.Error ?? "L'action a échoué."); });
        _session.UnlockFailed += error => Ui(() => OnUnlockFailed(error));
        _session.ShieldCompleted += r => Ui(() => { if (r.Ok) return; ShowNotice(r.Error ?? "L'écran de verrouillage n'a pas répondu."); WatchTool.IsChecked = false; });
        _session.EnrollCompleted += r => Ui(() =>
        {
            ShowNotice(r.Ok ? $"{DisplayName} reconnaîtra désormais cet appareil : plus besoin de mot de passe." : r.Error ?? "L'appareil n'a pas été enregistré.");
            TrustTool.Visibility = r.Ok ? Visibility.Collapsed : Visibility.Visible;
        });
        _session.StatsUpdated += s => Ui(() => OnStats(s));

        core.Health.Watch(_session);
        _session.ActivityReceived += r => Ui(() => OnActivityReport(r));
        _session.ScreenPowerReceived += r => Ui(() => OnScreenPowerReport(r));
        _session.ScreenPowerSet += r => Ui(() => OnScreenPowerSet(r));
        _activityTimer.Tick += (_, _) => ShowActivity();

        Stage.MouseMove += (_, e) => SendMouse(MouseKind.Move, e);
        Stage.MouseDown += (_, e) => { Stage.CaptureMouse(); SendMouse(MouseKind.Button, e, ToButton(e.ChangedButton), true); };
        Stage.MouseUp += (_, e) =>
        {
            SendMouse(MouseKind.Button, e, ToButton(e.ChangedButton));
            if (Mouse.LeftButton == MouseButtonState.Released && Mouse.RightButton == MouseButtonState.Released && Mouse.MiddleButton == MouseButtonState.Released) Stage.ReleaseMouseCapture();
        };
        Stage.MouseWheel += (_, e) => SendMouse(MouseKind.Wheel, e, delta: e.Delta);
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)!.AddHook(OnWindowMessage);
        Activated += (_, _) => UpdateKeyboard();
        Deactivated += (_, _) => UpdateKeyboard();
        StateChanged += (_, _) => UpdateKeyboard();
        Closed += OnClosed;

        OnState(SessionState.Connecting, null);
        _session.Start();
    }

    public string TargetId { get; }
    public string DisplayName { get; private set; }
    public RemoteSession Session => _session;
    private SavedComputer? Saved => _core.Settings.Computers.FirstOrDefault(c => c.Id == TargetId);
    private bool Allows(SessionPermissions p) => _session.Access?.Permissions.HasFlag(p) == true;
    private bool Live => _session.State == SessionState.Connected && Overlay.Visibility != Visibility.Visible;

    private void Ui(Action action) => Dispatcher.BeginInvoke(() => { if (!_closed) action(); });
    public void RetryNow() => _session.RetryNow();
    public bool Ended => _session.State == SessionState.Closed;

    // ---------------------------------------------------------------- états

    private void ShowOverlay(string title, string? text, bool busy = false, bool password = false, bool approval = false, bool mfa = false, bool retry = false, string close = "annuler")
    {
        static Visibility V(bool b) => b ? Visibility.Visible : Visibility.Collapsed;
        OverlayTitle.Text = title;
        OverlayText.Text = text ?? "";
        OverlayText.Visibility = V(!string.IsNullOrEmpty(text));
        Busy.Visibility = V(busy);
        PasswordForm.Visibility = V(password);
        AskApproval.Visibility = V(approval);
        MfaForm.Visibility = V(mfa);
        Retry.Visibility = V(retry);
        CloseButton.Content = close;
        Overlay.Visibility = Visibility.Visible;
        UpdateKeyboard();
    }

    private void OnState(SessionState state, string? message)
    {
        if (state != SessionState.Connected) { SetCanUnlock(false); SetShield(false, false); _unlocking = null; _activityTimer.Stop(); ActivityTool.Visibility = ScreensTool.Visibility = Visibility.Collapsed; _screenPower = []; }
        Tools.IsEnabled = ScreenTabs.IsEnabled = state == SessionState.Connected;
        StatsArea.Visibility = state == SessionState.Connected ? Visibility.Visible : Visibility.Hidden;
        switch (state)
        {
            case SessionState.Connecting: ShowOverlay($"Connexion à {DisplayName}", "Recherche du meilleur chemin entre les deux ordinateurs…", busy: true); break;
            case SessionState.Authenticating: ShowOverlay($"Connexion à {DisplayName}", "Liaison chiffrée établie. Vérification de l'accès…", busy: true); break;
            case SessionState.WaitingApproval: ShowOverlay("Accord demandé", message, busy: true); break;
            case SessionState.Reconnecting: ShowOverlay("Connexion interrompue", message ?? "Reconnexion en cours…", busy: true, retry: true, close: "fermer"); break;
            case SessionState.Closed:
                if (_fullScreen) ToggleFullScreen();
                _clipboard?.Dispose();
                _clipboard = null;
                ShowOverlay("Session terminée", message, close: "fermer");
                break;
            case SessionState.Connected:
                Overlay.Visibility = Visibility.Collapsed;
                UpdateKeyboard();
                _ = _session.WatchActivityAsync();
                _ = _session.WatchScreenPowerAsync();
                break;
        }
    }

    private void OnAuthenticated(AuthResult access, byte[] hostKey)
    {
        var host = access.Host!;
        var saved = Saved;
        var name = saved is { Renamed: true } ? saved.Name : host.Name;
        if (saved is not null || !host.OneTime) _core.Remember((saved ?? new SavedComputer(TargetId, name)) with
        {
            Name = name, PublicKey = hostKey, MacAddresses = host.MacAddresses, OperatingSystem = host.OperatingSystem, ServiceMode = host.ServiceMode, LastConnected = DateTimeOffset.Now
        });
        DisplayName = name;
        Title = $"{name} - PerrScale";
        ToolTipService.SetToolTip(StatsArea, $"{host.OperatingSystem}\nIdentifiant {DeviceId.Format(TargetId)}\nEmpreinte {DeviceId.Fingerprint(hostKey)}\nCette session est chiffrée de bout en bout.");

        TrustTool.Visibility = access.CanEnroll ? Visibility.Visible : Visibility.Collapsed;
        SasTool.IsEnabled = PowerTool.IsEnabled = Allows(SessionPermissions.Power);
        RenderTool.IsEnabled = Allows(SessionPermissions.FileRead) && Allows(SessionPermissions.FileWrite) && Allows(SessionPermissions.ControlInput);
        FilesTool.IsEnabled = Allows(SessionPermissions.FileRead) || Allows(SessionPermissions.FileWrite);
        TypeTool.IsEnabled = SystemKeys.IsEnabled = Allows(SessionPermissions.ControlInput);
        if (Allows(SessionPermissions.Clipboard)) _clipboard ??= new ClipboardSync(c => _ = _session.SendClipboardAsync(c));
        if (!Allows(SessionPermissions.ControlInput)) ShowNotice("Vous pouvez regarder cet écran, mais pas utiliser son clavier ni sa souris.");
        OnCursorShape(_cursorShape);
    }

    private void OnDesktopState(DesktopState state)
    {
        _stickyNotice = state.Status switch
        {
            DesktopStatus.Normal => null,
            DesktopStatus.Locked => null, // l'écran de verrouillage est visible et utilisable
            _ => state.Message
        };
        ShowSticky();
        SetCanUnlock(state.CanUnlock && Allows(SessionPermissions.ControlInput));
        SetShield(state.CanShield && Allows(SessionPermissions.ControlInput), state.Shielded);
        if (WatchTool.IsChecked != state.ShieldWatching) WatchTool.IsChecked = state.ShieldWatching;
        if (state.Status == DesktopStatus.Normal)
        {
            _unlockOnArrival = false;
            if (_unlocking is not { } done) return;
            _unlocking = null;
            if (done.Keep) Keep(done.Secret); // seulement maintenant : un mot de passe erroné n'est jamais mémorisé
            ShowNotice(done.Keep ? $"{DisplayName} est déverrouillé. Son mot de passe est mémorisé sur cet ordinateur." : $"{DisplayName} est déverrouillé.");
        }
        else if (_canUnlock && _unlockOnArrival) { _unlockOnArrival = false; Unlock(); }
        else if (_canUnlock && _unlocking is null) ShowNotice($"{DisplayName} est verrouillé. Cliquez sur « déverrouiller », ou tapez votre mot de passe Windows directement.");
    }

    // ---------------------------------------------------------------- écran de verrouillage PerrScale

    private void SetShield(bool offered, bool shielded)
    {
        ShieldTool.Visibility = offered && !shielded ? Visibility.Visible : Visibility.Collapsed;
        WatchTool.Visibility = offered ? Visibility.Visible : Visibility.Collapsed;
        UnshieldTool.Visibility = offered && shielded ? Visibility.Visible : Visibility.Collapsed;
        if (offered && shielded && !_shielded) ShowNotice($"L'écran de {DisplayName} est verrouillé par PerrScale : sur place, personne ne peut utiliser sa session. Cliquez sur « lever le verrou » pour y travailler.");
        _shielded = offered && shielded;
    }

    private void OnWatchInput(object sender, RoutedEventArgs e)
    {
        var on = WatchTool.IsChecked == true;
        _ = _session.WatchInputAsync(on);
        if (on) ShowNotice($"Garde activée : si quelqu'un touche le clavier ou la souris de {DisplayName}, son écran se verrouille.");
    }

    private void OnShield(object sender, RoutedEventArgs e)
    {
        if (sender != ShieldTool) { _ = _session.ShieldAsync(false); return; }
        Open(ShieldTool,
            ("Écran de verrouillage PerrScale", false, () => _ = _session.ShieldAsync(true, ShieldStyle.Lock)),
            ("Écran de mise à jour Windows (un clic montre le verrouillage)", false, () => _ = _session.ShieldAsync(true, ShieldStyle.Update)));
    }

    // ---------------------------------------------------------------- activité sur place

    private void OnActivityReport(ActivityReport report)
    {
        // Prévenir quand quelqu'un se met à utiliser l'ordinateur, pas à chaque geste.
        var known = _activity;
        _activity = report;
        _activityOffset = report.Now - DateTimeOffset.Now; // les deux horloges peuvent différer
        if (known is not null && report.Last is { } last && (known.Last is not { } before || last - before > TimeSpan.FromMinutes(2)) && report.Periods is [.., var period])
            ShowNotice($"Quelqu'un utilise {(period is { Keyboard: true, Mouse: true } ? "le clavier et la souris" : period.Keyboard ? "le clavier" : "la souris")} de {DisplayName}" + (period.Shielded ? ", alors que son écran est verrouillé." : "."));
        ActivityTool.Visibility = Visibility.Visible;
        _activityTimer.Start();
        ShowActivity();
    }

    /// <summary>Le dernier relevé, ramené à maintenant.</summary>
    private ActivityReport? CurrentActivity => _activity is { } a ? a with { Now = DateTimeOffset.Now + _activityOffset } : null;

    private void ShowActivity()
    {
        if (CurrentActivity is not { } a) return;
        var text = a.Last is { } last ? "sur place : " + ActivityFormat.Ago(last, a.Now) : "sur place : personne";
        if (!text.Equals(ActivityTool.Content)) ActivityTool.Content = text;
    }

    private void OnActivity(object sender, RoutedEventArgs e)
    {
        if (_activityWindow is null)
        {
            _activityWindow = new ActivityWindow(DisplayName, () => CurrentActivity) { Owner = this };
            _activityWindow.Closed += (_, _) => _activityWindow = null;
            _activityWindow.Show();
        }
        PerrScale.App.Ui.BringToFront(_activityWindow);
    }

    // ---------------------------------------------------------------- moniteurs allumés ou éteints

    private void OnScreenPowerReport(ScreenPowerReport report)
    {
        var before = _screenPower;
        _screenPower = report.Screens.DistinctBy(s => s.Name).ToDictionary(s => s.Name, s => s.State);
        ScreensTool.Visibility = _screenPower.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ScreensTool.Content = ScreenPowerFormat.Summary(_screenPower.Values);
        if (_screens is not { } screens) return;
        OnScreens(screens); // les onglets portent l'état de leur écran

        // Prévenir quand un moniteur change d'état : quelqu'un vient peut-être de s'installer, ou de partir.
        var titles = screens.Titles();
        var changed = screens.Monitors.Select((m, i) => (Title: titles[i], Was: before.GetValueOrDefault(m.Name), Now: _screenPower.GetValueOrDefault(m.Name)))
            .Where(c => c.Was != ScreenState.Unknown && c.Now != ScreenState.Unknown && ScreenPowerFormat.IsDark(c.Was) != ScreenPowerFormat.IsDark(c.Now)).ToArray();
        if (changed.Length > 0) ShowNotice($"Sur {DisplayName} : " + string.Join(", ", changed.Select(c => $"{c.Title} {ScreenPowerFormat.State(c.Now)}")) + ".");
    }

    private void OnScreenPower(object sender, RoutedEventArgs e)
    {
        if (_screens is not { } screens) return;
        var titles = screens.Titles();
        var items = screens.Monitors.Select((m, i) => ($"{titles[i]} : {ScreenPowerFormat.State(_screenPower.GetValueOrDefault(m.Name))}", m.Id == screens.Current, (Action)(() => ShowScreen(m.Id)))).ToList();
        if (Allows(SessionPermissions.ControlInput))
        {
            // Seuls les moniteurs qui répondent par leur câble se commandent : les autres n'ont pas d'état connu.
            var known = screens.Monitors.Select((m, i) => (m.Name, Title: titles[i], State: _screenPower.GetValueOrDefault(m.Name))).Where(s => s.State != ScreenState.Unknown).ToArray();
            foreach (var s in known)
            {
                var dark = ScreenPowerFormat.IsDark(s.State);
                items.Add(($"{(dark ? "Rallumer" : "Éteindre")} : {s.Title}", false, () => SetScreenPower(s.Name, s.Title, !dark)));
            }
            if (known.Length > 1)
            {
                items.Add(("Éteindre tous les moniteurs", false, () => SetScreenPower(null, "tous les moniteurs", false)));
                items.Add(("Rallumer tous les moniteurs", false, () => SetScreenPower(null, "tous les moniteurs", true)));
            }
        }
        Open(ScreensTool, [.. items]);
    }

    private readonly Dictionary<string, string> _screenOrders = [];

    private void SetScreenPower(string? name, string title, bool on)
    {
        _screenOrders[name ?? ""] = title;
        ShowNotice($"{(on ? "Rallumage" : "Extinction")} demandé{(on ? "" : "e")} : {title}.");
        _ = _session.SetScreenPowerAsync(name, on);
    }

    private void OnScreenPowerSet(ScreenPowerCommandResult result)
    {
        var title = _screenOrders.GetValueOrDefault(result.Name ?? "") ?? "le moniteur";
        if (result.Error is { } error) ShowNotice($"Sur {DisplayName}, {title} : {error}");
        else if (!result.On) ShowNotice($"Sur {DisplayName} : {title} éteint{(result.Name is null ? "s" : "")}. Vous voyez toujours l'image d'ici ; personne ne la voit sur place.");
    }

    private void ShowScreen(int id)
    {
        if (_screens is { } s) _screens = s with { Current = id }; // l'hôte le confirmera ; d'ici là, les onglets peuvent être redessinés
        _ = _session.SetViewAsync(_session.View with { MonitorId = id });
    }

    // ---------------------------------------------------------------- déverrouillage

    private void SetCanUnlock(bool value)
    {
        _canUnlock = value;
        UnlockTool.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        TypeTool.Visibility = value ? Visibility.Collapsed : Visibility.Visible; // inutile sur l'écran de connexion, et la barre tient ainsi sur une ligne
    }

    private void Keep(string? secret) { if (Saved is { } s && s.UnlockSecret != secret) _core.Remember(s with { UnlockSecret = secret }); }

    private void OnUnlock(object sender, RoutedEventArgs e)
    {
        if (Saved?.UnlockSecret is null) { Unlock(); return; }
        Open(UnlockTool,
            ("Déverrouiller", false, Unlock),
            ("Avec un autre mot de passe…", false, AskUnlock),
            ("Oublier le mot de passe mémorisé", false, () => { Keep(null); ShowNotice("Mot de passe oublié. Il vous sera demandé la prochaine fois."); }));
    }

    /// <summary>Déverrouille avec le mot de passe mémorisé, ou le demande.</summary>
    public void Unlock()
    {
        if (!_canUnlock || _unlocking is not null) return;
        if (Saved?.UnlockSecret is { } secret) Send(secret, keep: false, saved: true);
        else AskUnlock();
    }

    private void AskUnlock()
    {
        if (DialogWindow.AskSecret(this, $"Déverrouiller {DisplayName}", $"Mot de passe Windows du compte affiché sur {DisplayName}, ou code PIN si c'est lui que l'écran demande. Il est envoyé chiffré, et c'est Windows qui le vérifie.",
                "Déverrouiller", "Mémoriser sur cet ordinateur, chiffré par Windows. Toute personne qui utilise votre session ici pourra alors déverrouiller l'autre PC.") is { } answer)
            Send(answer.Secret, answer.Keep, saved: false);
    }

    private void Send(string secret, bool keep, bool saved)
    {
        if (!_canUnlock || _unlocking is not null) return; // déverrouillé entre-temps
        _unlocking = (secret, keep, saved);
        ShowNotice("Déverrouillage…");
        _ = _session.UnlockAsync(secret);
        _ = GiveUpAsync();
    }

    /// <summary>L'hôte répond en 12 s environ ; sans nouvelles (session Windows qui change, coupure), on rend la main.</summary>
    private async Task GiveUpAsync()
    {
        var attempt = ++_unlockAttempt;
        await Task.Delay(TimeSpan.FromSeconds(25));
        if (_closed || attempt != _unlockAttempt || _unlocking is null) return;
        _unlocking = null;
        ShowNotice("Pas de réponse au déverrouillage. Regardez l'écran distant avant de réessayer.");
    }

    private void OnUnlockFailed(string error)
    {
        var saved = _unlocking is { Saved: true };
        _unlocking = null;
        if (saved) Keep(null); // le réessayer à chaque fois finirait par bloquer le compte
        ShowNotice(saved ? error + " Le mot de passe mémorisé a été oublié." : error);
    }

    private void ShowSticky()
    {
        _noticeTimer.Stop();
        NoticeText.Text = _stickyNotice ?? "";
        Notice.Visibility = _stickyNotice is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowNotice(string text)
    {
        NoticeText.Text = text;
        Notice.Visibility = Visibility.Visible;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    private void OnStats(SessionStats s)
    {
        Stats.Text = $"{(s.PingMs < 1 ? "< 1" : s.PingMs.ToString("0"))} ms  {s.ReceivedMbps:0.0} Mbit/s  {s.FramesPerSecond:0} i/s  {(s.Kind == TransportKind.Direct ? "direct" : "relais")}";
        Meter.Value = s.PingMs;
    }

    // ---------------------------------------------------------------- authentification

    public async Task<PasswordAnswer?> AskPasswordAsync(string? previousError, bool passwordAvailable, bool approvalAvailable, CancellationToken ct)
    {
        // Le code déjà saisi sur l'accueil n'est présenté qu'une fois ; refusé, on redemande.
        if (Interlocked.Exchange(ref _code, null) is { } code && previousError is null && passwordAvailable) return new PasswordAnswer(code, false);
        var answer = new TaskCompletionSource<PasswordAnswer?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _ = ct.Register(() => answer.TrySetCanceled());
        await Dispatcher.InvokeAsync(() =>
        {
            _passwordAnswer = answer;
            ShowOverlay(DisplayName, previousError ?? (passwordAvailable ? "Saisissez le code affiché sur l'autre ordinateur, ou son mot de passe permanent." : "Cet ordinateur demande l'accord de la personne présente."),
                password: passwordAvailable, approval: approvalAvailable);
            OverlayText.SetResourceReference(TextBlock.ForegroundProperty, previousError is null ? "Muted" : "Bad");
            Password.Clear();
            Password.Focus();
        });
        var result = await answer.Task;
        await Dispatcher.InvokeAsync(() =>
        {
            OverlayText.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            Password.Clear();
            if (result is not null) ShowOverlay($"Connexion à {DisplayName}", "Vérification de l'accès…", busy: true);
        });
        return result;
    }

    public async Task<string?> AskMfaAsync(bool previousRejected, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _ = ct.Register(() => answer.TrySetCanceled());
        await Dispatcher.InvokeAsync(() =>
        {
            _mfaAnswer = answer;
            ShowOverlay("Code de vérification", previousRejected ? "Code refusé. Attendez le code suivant dans votre application, puis saisissez-le." : "Saisissez le code à 6 chiffres de votre application d'authentification.", mfa: true);
            Mfa.Clear();
            Mfa.Focus();
        });
        var result = await answer.Task;
        await Dispatcher.InvokeAsync(() => ShowOverlay($"Connexion à {DisplayName}", "Vérification du code…", busy: true));
        return result;
    }

    private void OnPassword(object sender, RoutedEventArgs e) { if (Password.Password.Length > 0) _passwordAnswer?.TrySetResult(new PasswordAnswer(Password.Password, false)); }
    private void OnPasswordKey(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) OnPassword(sender, e); }
    private void OnAskApproval(object sender, RoutedEventArgs e) => _passwordAnswer?.TrySetResult(new PasswordAnswer(null, true));
    private void OnMfa(object sender, RoutedEventArgs e) { if (Mfa.Text.Count(char.IsAsciiDigit) == 6) _mfaAnswer?.TrySetResult(Mfa.Text); }
    private void OnMfaKey(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) OnMfa(sender, e); }
    private void OnRetry(object sender, RoutedEventArgs e) => RetryNow();
    private void OnClose(object sender, RoutedEventArgs e) => Close();

    // ---------------------------------------------------------------- image

    private Task RenderAsync(RemoteImage image, IReadOnlyList<FrameRect> rects) => Dispatcher.InvokeAsync(() => Draw(image, rects), DispatcherPriority.Render).Task;

    private unsafe void Draw(RemoteImage image, IReadOnlyList<FrameRect> rects)
    {
        if (_closed) return;
        if (image != _shown)
        {
            _shown?.Dispose();
            _shown = image;
            if (_bitmap is null || _bitmap.PixelWidth != image.Width || _bitmap.PixelHeight != image.Height)
                Picture.Source = _bitmap = new WriteableBitmap(image.Width, image.Height, 96, 96, PixelFormats.Bgr32, null);
        }
        _bitmap!.Lock();
        try
        {
            lock (image.Gate)
            {
                var source = (byte*)image.Bitmap.GetPixels();
                if (source is null) return;
                var target = (byte*)_bitmap.BackBuffer;
                int from = image.Bitmap.RowBytes, to = _bitmap.BackBufferStride;
                foreach (var r in rects)
                {
                    for (var y = r.Y; y < r.Y + r.Height; y++)
                        Buffer.MemoryCopy(source + (long)y * from + r.X * 4, target + (long)y * to + r.X * 4, r.Width * 4, r.Width * 4);
                    _bitmap.AddDirtyRect(new Int32Rect(r.X, r.Y, r.Width, r.Height));
                }
            }
        }
        finally { _bitmap.Unlock(); }
    }

    // ---------------------------------------------------------------- souris et clavier

    private static MouseButtonId ToButton(MouseButton b) => b switch
    {
        MouseButton.Right => MouseButtonId.Right, MouseButton.Middle => MouseButtonId.Middle,
        MouseButton.XButton1 => MouseButtonId.X1, MouseButton.XButton2 => MouseButtonId.X2, _ => MouseButtonId.Left
    };

    private void SendMouse(MouseKind kind, MouseEventArgs e, MouseButtonId button = MouseButtonId.Left, bool down = false, int delta = 0)
    {
        if (_fullScreen && kind == MouseKind.Move && e.GetPosition(this).Y < 3) Bar.Visibility = Visibility.Visible;
        SendMouse(kind, e.GetPosition(Picture), button, down, delta);
    }

    private void SendMouse(MouseKind kind, Point p, MouseButtonId button, bool down, int delta)
    {
        if (!Live || !Allows(SessionPermissions.ControlInput) || Picture.ActualWidth < 1 || Picture.ActualHeight < 1) return;
        var outside = p.X < 0 || p.Y < 0 || p.X > Picture.ActualWidth || p.Y > Picture.ActualHeight;
        if (outside && !Stage.IsMouseCaptured) return;
        static ushort Scale(double v, double size) => (ushort)Math.Clamp(v / size * 65535, 0, 65535);
        _ = _session.SendMouseAsync(new MouseMessage(kind, button, down, Scale(p.X, Picture.ActualWidth), Scale(p.Y, Picture.ActualHeight), (short)Math.Clamp(delta, short.MinValue, short.MaxValue)));
    }

    private nint OnWindowMessage(nint window, int message, nint w, nint l, ref bool handled)
    {
        const int horizontalWheel = 0x020E;
        if (message != horizontalWheel) return 0;
        SendMouse(MouseKind.HorizontalWheel, Mouse.GetPosition(Picture), MouseButtonId.Left, false, (short)((w >> 16) & 0xFFFF));
        handled = true;
        return 0;
    }

    /// <summary>Le clavier n'est capté que si cette fenêtre est active, la session établie et aucun menu ouvert.</summary>
    private void UpdateKeyboard()
    {
        // Réduite, la fenêtre peut rester « active » pour Windows : elle garderait Alt+Tab et la touche Windows pour l'autre ordinateur.
        var wanted = !_closed && IsActive && WindowState != WindowState.Minimized && !_menuOpen && Live && Allows(SessionPermissions.ControlInput);
        if (wanted == (_keyboard is not null)) return;
        if (wanted)
        {
            _keyboard = new KeyboardHook(k => _ = _session.SendKeyAsync(k), () => Ui(ToggleFullScreen), SystemKeys.IsChecked == true);
            return;
        }
        _keyboard!.Dispose();
        _keyboard = null;
        _ = _session.ReleaseKeysAsync(); // aucune touche ne reste enfoncée là-bas
    }

    private void OnSystemKeys(object sender, RoutedEventArgs e) { if (_keyboard is { } k) k.CaptureSystemKeys = SystemKeys.IsChecked == true; }

    private void OnCursorShape(CursorShapeMessage? shape)
    {
        _cursorShape = shape;
        if (shape is null) return;
        if (Allows(SessionPermissions.ControlInput)) { RemoteCursor.Visibility = Visibility.Collapsed; Stage.Cursor = CursorFactory.Create(shape); }
        else { Stage.Cursor = null; RemoteCursor.Source = CursorFactory.Image(shape); }
    }

    private void OnCursorMoved(int x, int y)
    {
        if (Allows(SessionPermissions.ControlInput) || _bitmap is null || _cursorShape is null) return;
        RemoteCursor.Visibility = x < 0 ? Visibility.Collapsed : Visibility.Visible;
        var scale = Picture.ActualWidth / _bitmap.PixelWidth;
        var origin = Picture.TranslatePoint(new Point(x * scale, y * scale), Stage);
        Canvas.SetLeft(RemoteCursor, origin.X - _cursorShape.HotX);
        Canvas.SetTop(RemoteCursor, origin.Y - _cursorShape.HotY);
    }

    // ---------------------------------------------------------------- barre d'outils

    private void Open(UIElement target, params (string, bool, Action)[] items)
    {
        var menu = PerrScale.App.Ui.Menu(target, items);
        _menuOpen = true;
        UpdateKeyboard();
        menu.Closed += (_, _) => { _menuOpen = false; UpdateKeyboard(); };
        menu.IsOpen = true;
    }

    /// <summary>Un onglet par écran distant, dans leur ordre sur le bureau, précédés de « tous les écrans ».</summary>
    private void OnScreens(ScreenInfo screen)
    {
        _screens = screen;
        ScreenBar.Visibility = screen.Monitors.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        ScreenTabs.Children.Clear();
        if (screen.Monitors.Length < 2) return;

        Add(Monitors.AllMonitors, "screens", null, "Tous les écrans");
        var titles = screen.Titles();
        for (var i = 0; i < titles.Length; i++)
        {
            var m = screen.Monitors[i];
            var power = _screenPower.GetValueOrDefault(m.Name);
            Add(m.Id, "screen", ScreenPowerFormat.IsDark(power) ? $"{titles[i]} ({ScreenPowerFormat.State(power)})" : titles[i],
                $"{titles[i]}, {m.Width} × {m.Height}{(m.Primary ? ", écran principal" : "")}{(_screenPower.ContainsKey(m.Name) ? ", " + ScreenPowerFormat.State(power) : "")}");
        }

        void Add(int id, string icon, string? title, string description)
        {
            var tab = new RadioButton
            {
                Style = (Style)FindResource("ScreenTab"), ToolTip = description, IsChecked = id == screen.Current,
                Content = title is null ? null : new TextBlock { Text = title, Margin = new Thickness(10, 0, 0, 0), MaxWidth = 280, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis }
            };
            Deco.SetIcon(tab, icon);
            AutomationProperties.SetName(tab, description);
            tab.Checked += (_, _) => ShowScreen(id);
            ScreenTabs.Children.Add(tab);
        }
    }

    private void OnQuality(object sender, RoutedEventArgs e)
    {
        Open(QualityTool,
            Choice("Automatique (selon le réseau)", QualityMode.Auto, 30),
            Choice("Image nette (texte, détails)", QualityMode.Sharp, 30),
            Choice("Fluidité (réseau lent)", QualityMode.Fast, 30),
            Choice("Automatique, jusqu'à 60 images/s", QualityMode.Auto, 60));
        (string, bool, Action) Choice(string label, QualityMode mode, int fps) =>
            (label, _session.View.Quality == mode && _session.View.MaxFps == fps, () => _ = _session.SetViewAsync(_session.View with { Quality = mode, MaxFps = fps }));
    }

    private void OnSecureAttention(object sender, RoutedEventArgs e) => _ = _session.PowerAsync(PowerAction.SecureAttention);

    private void OnTypeClipboard(object sender, RoutedEventArgs e)
    {
        string text;
        try { text = Clipboard.GetText(); } catch (System.Runtime.InteropServices.COMException) { return; }
        if (text.Length == 0) ShowNotice("Le presse-papiers de cet ordinateur ne contient pas de texte.");
        else if (text.Length > 10_000) ShowNotice("Ce texte est trop long pour être frappé (10 000 caractères au maximum).");
        else _ = _session.TypeTextAsync(text);
    }

    private void OnPower(object sender, RoutedEventArgs e)
    {
        var portable = _session.Access?.Host is { ServiceMode: false };
        var warning = portable ? " Sans le service PerrScale, il faudra que quelqu'un y rouvre PerrScale pour vous reconnecter." : "";
        Open(PowerTool,
            ("Verrouiller Windows", false, () => _ = _session.PowerAsync(PowerAction.Lock)),
            ("Fermer la session Windows…", false, () => Ask(PowerAction.SignOut, "Fermer la session", "Les programmes ouverts seront fermés." + warning)),
            ("Mettre en veille…", false, () => Ask(PowerAction.Sleep, "Mettre en veille", "La connexion s'arrêtera. Pour le réveiller, utilisez « réveiller » dans la liste des ordinateurs.")),
            ("Redémarrer…", false, () => Ask(PowerAction.Restart, "Redémarrer", "Les programmes ouverts seront fermés." + warning)),
            ("Éteindre…", false, () => Ask(PowerAction.Shutdown, "Éteindre", "Les programmes ouverts seront fermés. Le rallumage à distance dépend du Wake-on-LAN de cet ordinateur.")));
        void Ask(PowerAction action, string title, string text)
        {
            if (DialogWindow.Confirm(this, title, $"{title} {DisplayName} ? {text}", title)) _ = _session.PowerAsync(action);
        }
    }

    private void OnTrust(object sender, RoutedEventArgs e)
    {
        if (!DialogWindow.Confirm(this, "Faire confiance", $"{DisplayName} acceptera les prochaines connexions de cet appareil sans mot de passe. Vous pourrez révoquer cet accès à tout moment sur {DisplayName}.", "Faire confiance")) return;
        ShowNotice("Demande envoyée…");
        _ = _session.EnrollAsync();
    }

    private FilesWindow OpenFiles()
    {
        if (_files is null)
        {
            _files = new FilesWindow(_session, DisplayName) { Owner = this };
            _files.Closed += (_, _) => _files = null;
            _files.Show();
        }
        PerrScale.App.Ui.BringToFront(_files);
        return _files;
    }

    private void OnRender(object sender, RoutedEventArgs e)
    {
        if (_render is null)
        {
            _render = new RenderWindow(_core, _session, DisplayName) { Owner = this };
            _render.Closed += (_, _) => _render = null;
            _render.Show();
        }
        PerrScale.App.Ui.BringToFront(_render);
    }

    private void OnFiles(object sender, RoutedEventArgs e) => OpenFiles();

    private bool CanDrop(DragEventArgs e) => Live && Allows(SessionPermissions.FileWrite) && e.Data.GetDataPresent(DataFormats.FileDrop);
    private void OnDragOver(object sender, DragEventArgs e) { e.Effects = CanDrop(e) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; }
    private void OnDrop(object sender, DragEventArgs e) { if (CanDrop(e)) OpenFiles().UploadToDesktop((string[])e.Data.GetData(DataFormats.FileDrop)); }

    // ---------------------------------------------------------------- plein écran

    private void OnFullScreen(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private void ToggleFullScreen()
    {
        _fullScreen = !_fullScreen;
        FullScreen.Content = _fullScreen ? "quitter le plein écran" : "plein écran";
        Minimize.Visibility = EndSession.Visibility = _fullScreen ? Visibility.Visible : Visibility.Collapsed; // la croix de Windows n'est plus là
        if (_fullScreen)
        {
            _beforeFullScreen = WindowState;
            WindowState = WindowState.Normal; // sinon la barre des tâches reste visible
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.CanMinimize; // « NoResize » empêcherait la barre des tâches de la réduire et de la rappeler
            WindowState = WindowState.Maximized;
            Grid.SetRow(Bar, 1);
            Bar.VerticalAlignment = VerticalAlignment.Top;
            Bar.Visibility = Visibility.Collapsed;
            ShowNotice("Placez la souris tout en haut pour afficher la barre. Ctrl+Alt+Entrée pour quitter le plein écran.");
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            WindowState = _beforeFullScreen;
            Grid.SetRow(Bar, 0);
            Bar.VerticalAlignment = VerticalAlignment.Stretch;
            Bar.Visibility = Visibility.Visible;
        }
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnBarLeave(object sender, MouseEventArgs e) { if (_fullScreen && !_menuOpen) Bar.Visibility = Visibility.Collapsed; }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        UpdateKeyboard();
        _passwordAnswer?.TrySetResult(null);
        _mfaAnswer?.TrySetResult(null);
        _clipboard?.Dispose();
        _ = Task.Run(async () => await _session.DisposeAsync());
    }
}
