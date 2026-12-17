using PerrScale.Client;
using PerrScale.Core.Monitoring;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;
using SkiaSharp;
using SkiaSharp.Views.Maui;
using SkiaSharp.Views.Maui.Controls;

namespace PerrScale.Mobile.Pages;

/// <summary>
/// L'écran d'un PC, commandé au doigt :
/// un appui = clic, un appui long = clic droit, glisser = glisser avec le bouton enfoncé,
/// deux doigts = zoom et déplacement de la vue, ou défilement quand la vue n'est pas zoomée.
/// </summary>
public sealed class ViewerPage : ContentPage, ICredentialPrompt
{
    private const float Slop = 18;                 // pixels : en deçà, le doigt n'a pas bougé
    private static readonly TimeSpan LongPress = TimeSpan.FromMilliseconds(550);

    private readonly MobileCore _core;
    private readonly string _id;
    private string _name;
    private readonly RemoteSession _session;
    private readonly SKCanvasView _canvas = new() { EnableTouchEvents = true, IgnorePixelScaling = false };
    private readonly Label _status = Theme.Text("Connexion…", 15, Theme.Muted);
    private readonly Button _unlock = Theme.Primary("déverrouiller Windows");
    private readonly Entry _keys = new() { Opacity = 0.01, HeightRequest = 1, WidthRequest = 1, HorizontalOptions = LayoutOptions.Start, VerticalOptions = LayoutOptions.Start, InputTransparent = true, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false, Keyboard = Keyboard.Plain };
    private readonly HorizontalStackLayout _special = new() { Spacing = 6, Padding = new(8, 6), IsVisible = false };

    private RemoteImage? _image;
    private int _redrawQueued;
    private DesktopState? _desktop;
    private ScreenPowerReport? _screenPower;
    private bool _closed, _enrollOffered;

    // Vue : zoom et décalage, en pixels de l'écran du téléphone.
    private float _zoom = 1, _offsetX, _offsetY;
    private SKRect _drawn;
    private SKPoint? _marker;

    // Gestes
    private readonly Dictionary<long, (SKPoint Start, SKPoint Now)> _fingers = [];
    private bool _dragging, _consumed, _twoFingers;
    private char _twoMode;                         // 'z' zoom, 'p' déplacement de la vue, 's' défilement
    private float _startDistance, _startZoom, _startOffsetX, _startOffsetY, _scrolled;
    private SKPoint _startMid;
    private IDispatcherTimer? _holdTimer;
    private const string Sentinel = "  ";
    private bool _resettingKeys;

    public ViewerPage(MobileCore core, string id, string name)
    {
        (_core, _id, _name) = (core, id, name);
        Title = name;
        _session = core.CreateSession(id, this);
        _session.Render = OnFrame;
        _session.StateChanged += (state, message) => MainThread.BeginInvokeOnMainThread(() => OnState(state, message));
        _session.Authenticated += (access, key) => MainThread.BeginInvokeOnMainThread(() => OnAuthenticated(access, key));
        _session.DesktopStateChanged += d => MainThread.BeginInvokeOnMainThread(() => OnDesktop(d));
        _session.UnlockFailed += error => MainThread.BeginInvokeOnMainThread(() => Notice(error));
        _session.ShieldCompleted += r => MainThread.BeginInvokeOnMainThread(() => { if (!r.Ok) Notice(r.Error ?? "L'écran de verrouillage n'a pas répondu."); });
        _session.PowerCompleted += r => MainThread.BeginInvokeOnMainThread(() => { if (!r.Ok) Notice(r.Error ?? "L'action a échoué."); });
        _session.ScreenPowerReceived += r => _screenPower = r;
        _session.ScreenPowerSet += r => MainThread.BeginInvokeOnMainThread(() => { if (r.Error is { } e) Notice(e); });
        _session.EnrollCompleted += r => MainThread.BeginInvokeOnMainThread(() => Notice(r.Ok ? $"{_name} reconnaîtra ce téléphone : plus besoin de code." : r.Error ?? "Le téléphone n'a pas été enregistré."));

        _canvas.PaintSurface += OnPaint;
        _canvas.Touch += OnTouch;
        _keys.Text = Sentinel;
        _keys.TextChanged += OnKeysChanged;
        _keys.Completed += async (_, _) => { await Key(0x0D, 0x1C); _keys.Focus(); };
        // Toucher Échap ou une flèche retire un instant le focus au champ : la barre ne disparaît que si le clavier est bien fermé.
        _keys.Unfocused += async (_, _) => { await Task.Delay(400); if (!_keys.IsFocused) _special.IsVisible = false; };
        _unlock.IsVisible = false;
        _unlock.Clicked += OnUnlock;

        foreach (var (label, vk, scan, extended) in new (string, ushort, ushort, bool)[]
        {
            ("échap", 0x1B, 0x01, false), ("tab", 0x09, 0x0F, false), ("←", 0x25, 0x4B, true), ("↑", 0x26, 0x48, true), ("↓", 0x28, 0x50, true), ("→", 0x27, 0x4D, true),
            ("suppr", 0x2E, 0x53, true), ("⊞", 0x5B, 0x5B, true)
        })
        {
            var b = new Button { Text = label, FontFamily = "BodyMedium", FontSize = 14, BackgroundColor = Theme.Surface, TextColor = Theme.Ink, CornerRadius = 3, Padding = new(12, 0), HeightRequest = 38, MinimumWidthRequest = 44 };
            b.Clicked += async (_, _) => { await Key(vk, scan, extended); _keys.Focus(); };
            _special.Children.Add(b);
        }

        var bar = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Star), new(GridLength.Star), new(GridLength.Star), new(GridLength.Star) }, BackgroundColor = Theme.Bg, Padding = new(4, 6) };
        bar.Add(BarButton("clavier", OnKeyboard), 0);
        bar.Add(BarButton("écrans", OnScreens), 1);
        bar.Add(BarButton("verrou", OnShield), 2);
        bar.Add(BarButton("moniteurs", OnMonitors), 3);
        bar.Add(BarButton("plus", OnMore), 4);

        // Les doigts traversent les messages pour atteindre l'image ; seul le bouton de déverrouillage les retient.
        var overlay = new VerticalStackLayout { Spacing = 14, Padding = 28, VerticalOptions = LayoutOptions.Center, InputTransparent = true, CascadeInputTransparent = false, Children = { _status, _unlock } };
        _status.InputTransparent = true;
        var stage = new Grid { BackgroundColor = Colors.Black };
        stage.Add(_canvas);
        stage.Add(overlay);
        stage.Add(_keys);
        var layout = new Grid { RowDefinitions = { new(GridLength.Star), new(GridLength.Auto), new(GridLength.Auto) } };
        layout.Add(stage, 0, 0);
        var specialBar = new ScrollView { Orientation = ScrollOrientation.Horizontal, Content = _special, BackgroundColor = Theme.Bg };
        specialBar.SetBinding(IsVisibleProperty, new Binding(nameof(IsVisible), source: _special)); // pas de bande vide quand le clavier est fermé
        layout.Add(specialBar, 0, 1);
        layout.Add(new VerticalStackLayout { Children = { Theme.Rule(), bar } }, 0, 2);
        Content = layout;
        ToolbarItems.Add(new ToolbarItem("quitter", null, async () => await Navigation.PopAsync()));
    }

    private static Button BarButton(string text, Action action)
    {
        var b = new Button { Text = text, FontFamily = "BodyMedium", FontSize = 13.5, BackgroundColor = Colors.Transparent, TextColor = Theme.Ink, Padding = 0, HeightRequest = 44 };
        b.Clicked += (_, _) => action();
        return b;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        DeviceDisplay.Current.KeepScreenOn = true;
        if (_session.State == SessionState.Connecting && !_closed) _session.Start();
    }

    protected override async void OnDisappearing()
    {
        base.OnDisappearing();
        // Une fenêtre modale (code, mot de passe) passe aussi par ici : la session ne se ferme qu'en quittant la page.
        if (Navigation.NavigationStack.Contains(this)) return;
        _closed = true;
        DeviceDisplay.Current.KeepScreenOn = false;
        await _session.DisposeAsync();
    }

    private bool Allows(SessionPermissions p) => _session.Access?.Permissions.HasFlag(p) == true;

    private void Notice(string text)
    {
        if (_closed) return;
        _ = DisplayAlert(_name, text, "ok");
    }

    // ---------------------------------------------------------------- session

    private void OnState(SessionState state, string? message)
    {
        _status.Text = state switch
        {
            SessionState.Connecting => "Connexion…",
            SessionState.Authenticating => "Vérification de l'accès…",
            SessionState.WaitingApproval => $"En attente de l'accord de la personne devant {_name}…",
            SessionState.Reconnecting => message is null ? "Connexion perdue. Nouvelle tentative…" : $"{message}\nNouvelle tentative…",
            SessionState.Closed => message ?? "Session terminée.",
            _ => ""
        };
        _status.IsVisible = state != SessionState.Connected || _image is null;
        if (state == SessionState.Connected && _image is null) _status.Text = "En attente de l'image…";
    }

    private async void OnAuthenticated(AuthResult access, byte[] key)
    {
        if (access.Host?.Name is { Length: > 0 } hostName && _core.Saved(_id) is not { } known) { _name = hostName; Title = hostName; }
        var saved = _core.Saved(_id);
        _core.Remember(new MobileComputer(_id, saved?.Name ?? _name) { PublicKey = key, MacAddresses = access.Host?.MacAddresses ?? saved?.MacAddresses ?? [] });
        if (access.Permissions.HasFlag(SessionPermissions.ViewScreen)) _ = _session.WatchScreenPowerAsync();
        if (access.CanEnroll && !access.DeviceTrusted && !_enrollOffered)
        {
            _enrollOffered = true;
            if (await DisplayAlert("Se souvenir de ce téléphone ?", $"{_name} ne demandera plus de code à ce téléphone. Vous pourrez le retirer de ses appareils de confiance.", "oui", "non"))
                await _session.EnrollAsync();
        }
    }

    private void OnDesktop(DesktopState d)
    {
        _desktop = d;
        var problem = d.Status is DesktopStatus.SecureUnavailable or DesktopStatus.Locked && d.Message is not null;
        _unlock.IsVisible = d.CanUnlock && Allows(SessionPermissions.ControlInput);
        if (problem) { _status.Text = d.Message; _status.IsVisible = true; }
        else if (_image is not null) _status.IsVisible = false;
    }

    public async Task<PasswordAnswer?> AskPasswordAsync(string? previousError, bool passwordAvailable, bool approvalAvailable, CancellationToken ct)
    {
        var text = previousError ?? (passwordAvailable ? "Saisissez le code affiché sur l'ordinateur, ou son mot de passe permanent." : "Cet ordinateur demande l'accord de la personne présente.");
        var answer = await MainThread.InvokeOnMainThreadAsync(() => SecretPage.AskAsync(Navigation, _name, text, previousError is not null, passwordAvailable, approvalAvailable));
        return answer switch { null => null, "" => new PasswordAnswer(null, true), _ => new PasswordAnswer(answer, false) };
    }

    public async Task<string?> AskMfaAsync(bool previousRejected, CancellationToken ct) =>
        await MainThread.InvokeOnMainThreadAsync(() => SecretPage.AskAsync(Navigation, "Code de vérification",
            previousRejected ? "Code refusé. Attendez le suivant dans votre application, puis saisissez-le." : "Saisissez le code à 6 chiffres de votre application d'authentification.",
            previousRejected, numeric: true));

    private async void OnUnlock(object? sender, EventArgs e)
    {
        var secret = await SecretPage.AskAsync(Navigation, "Déverrouiller Windows", "Mot de passe ou code PIN de la session Windows. PerrScale le saisit sur l'écran de connexion, sans le garder.", false);
        if (!string.IsNullOrEmpty(secret)) await _session.UnlockAsync(secret);
    }

    // ---------------------------------------------------------------- image

    private Task OnFrame(RemoteImage image, IReadOnlyList<FrameRect> rects)
    {
        // Nouvelle taille ou autre écran : le décodeur crée une autre image, et c'est l'affichage qui libère l'ancienne.
        if (!ReferenceEquals(_image, image)) { var old = _image; _image = image; old?.Dispose(); }
        // Une seule demande de dessin en attente : si l'écran du téléphone suit moins vite, les images intermédiaires sont sautées.
        if (Interlocked.Exchange(ref _redrawQueued, 1) == 0)
            MainThread.BeginInvokeOnMainThread(() =>
            {
                Interlocked.Exchange(ref _redrawQueued, 0);
                if (_closed) return;
                if (_status.IsVisible && _desktop?.Status is not (DesktopStatus.SecureUnavailable or DesktopStatus.Locked)) _status.IsVisible = false;
                _canvas.InvalidateSurface();
            });
        return Task.CompletedTask;
    }

    private void OnPaint(object? sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Black);
        if (_image is not { } image) return;
        var (cw, ch) = (e.Info.Width, (float)e.Info.Height);
        var fit = Math.Min(cw / (float)image.Width, ch / image.Height);
        var scale = fit * _zoom;
        var w = image.Width * scale;
        var h = image.Height * scale;
        // Le décalage est borné : l'image ne quitte jamais tout à fait l'écran.
        _offsetX = w <= cw ? 0 : Math.Clamp(_offsetX, (cw - w) / 2, (w - cw) / 2);
        _offsetY = h <= ch ? 0 : Math.Clamp(_offsetY, (ch - h) / 2, (h - ch) / 2);
        _drawn = SKRect.Create((cw - w) / 2 + _offsetX, (ch - h) / 2 + _offsetY, w, h);
        // Lissage à l'échelle de l'écran entier ; pixels nets une fois bien zoomé, pour lire un petit texte.
        var sampling = _zoom > 2.5f ? new SKSamplingOptions(SKFilterMode.Nearest) : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
        lock (image.Gate)
            if (image.Bitmap.Handle != IntPtr.Zero)
            {
                // Lecture sur place, sans copie : valable tant que le décodeur n'écrit pas, ce que garantit Gate.
                using var pixels = image.Bitmap.PeekPixels();
                using var picture = SKImage.FromPixels(pixels);
                canvas.DrawImage(picture, _drawn, sampling);
            }
        if (_marker is { } m && Allows(SessionPermissions.ControlInput))
        {
            var p = new SKPoint(_drawn.Left + m.X * _drawn.Width, _drawn.Top + m.Y * _drawn.Height);
            using var ring = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = 3, IsAntialias = true };
            using var shadow = new SKPaint { Color = new SKColor(0, 0, 0, 140), Style = SKPaintStyle.Stroke, StrokeWidth = 6, IsAntialias = true };
            canvas.DrawCircle(p, 14, shadow);
            canvas.DrawCircle(p, 14, ring);
        }
    }

    // ---------------------------------------------------------------- toucher

    /// <summary>Point de l'écran du téléphone → position dans l'écran distant, de 0 à 1.</summary>
    private SKPoint? ToRemote(SKPoint p)
    {
        if (_image is null || _drawn.Width <= 0) return null;
        return new SKPoint(Math.Clamp((p.X - _drawn.Left) / _drawn.Width, 0, 1), Math.Clamp((p.Y - _drawn.Top) / _drawn.Height, 0, 1));
    }

    private async Task Mouse(MouseKind kind, SKPoint remote, MouseButtonId button = MouseButtonId.Left, bool down = false, short delta = 0)
    {
        _marker = remote;
        await _session.SendMouseAsync(new MouseMessage(kind, button, down, (ushort)(remote.X * 65535), (ushort)(remote.Y * 65535), delta));
    }

    private async Task Click(SKPoint remote, MouseButtonId button)
    {
        await Mouse(MouseKind.Move, remote);
        await Mouse(MouseKind.Button, remote, button, true);
        await Mouse(MouseKind.Button, remote, button, false);
        _canvas.InvalidateSurface();
    }

    private static float Distance(SKPoint a, SKPoint b) => SKPoint.Distance(a, b);

    private async void OnTouch(object? sender, SKTouchEventArgs e)
    {
        e.Handled = true;
        var control = Allows(SessionPermissions.ControlInput);
        switch (e.ActionType)
        {
            case SKTouchAction.Pressed:
                _fingers[e.Id] = (e.Location, e.Location);
                if (_fingers.Count == 1)
                {
                    (_dragging, _consumed, _twoFingers) = (false, false, false);
                    _holdTimer?.Stop();
                    _holdTimer = Dispatcher.CreateTimer();
                    _holdTimer.Interval = LongPress;
                    _holdTimer.IsRepeating = false;
                    var id = e.Id;
                    _holdTimer.Tick += async (_, _) =>
                    {
                        // Appui long sans bouger : clic droit.
                        if (_fingers.Count != 1 || _dragging || _consumed || !_fingers.TryGetValue(id, out var f) || Distance(f.Start, f.Now) > Slop || !control) return;
                        _consumed = true;
                        if (ToRemote(f.Now) is { } r) { try { HapticFeedback.Default.Perform(HapticFeedbackType.LongPress); } catch (Exception) { /* une vibration en moins n'empêche pas le clic */ } await Click(r, MouseButtonId.Right); }
                    };
                    _holdTimer.Start();
                }
                else if (_fingers.Count == 2) await BeginTwoFingers();
                break;

            case SKTouchAction.Moved when _fingers.ContainsKey(e.Id):
                _fingers[e.Id] = (_fingers[e.Id].Start, e.Location);
                if (_fingers.Count == 1 && !_twoFingers && !_consumed && control)
                {
                    var f = _fingers[e.Id];
                    if (!_dragging && Distance(f.Start, f.Now) > Slop && ToRemote(f.Start) is { } from)
                    {
                        _dragging = true;
                        _holdTimer?.Stop();
                        await Mouse(MouseKind.Move, from);
                        await Mouse(MouseKind.Button, from, MouseButtonId.Left, true);
                    }
                    if (_dragging && ToRemote(f.Now) is { } to) { await Mouse(MouseKind.Move, to); _canvas.InvalidateSurface(); }
                }
                else if (_fingers.Count >= 2) await MoveTwoFingers(control);
                break;

            case SKTouchAction.Released or SKTouchAction.Cancelled when _fingers.Remove(e.Id, out var finger):
                _holdTimer?.Stop();
                if (_fingers.Count == 0)
                {
                    if (_dragging && ToRemote(e.Location) is { } end) { await Mouse(MouseKind.Move, end); await Mouse(MouseKind.Button, end, MouseButtonId.Left, false); }
                    else if (!_twoFingers && !_consumed && control && e.ActionType == SKTouchAction.Released && Distance(finger.Start, finger.Now) <= Slop && ToRemote(finger.Now) is { } at)
                        await Click(at, MouseButtonId.Left);
                    (_dragging, _twoFingers) = (false, false);
                }
                break;
        }
    }

    private async Task BeginTwoFingers()
    {
        _holdTimer?.Stop();
        if (_dragging && _fingers.Values.First().Now is var p && ToRemote(p) is { } r) await Mouse(MouseKind.Button, r, MouseButtonId.Left, false);
        (_dragging, _twoFingers, _consumed, _twoMode, _scrolled) = (false, true, true, ' ', 0);
        var (a, b) = Pair();
        _startDistance = Math.Max(1, Distance(a, b));
        _startMid = Mid(a, b);
        (_startZoom, _startOffsetX, _startOffsetY) = (_zoom, _offsetX, _offsetY);
    }

    private (SKPoint, SKPoint) Pair() { var two = _fingers.Values.Take(2).Select(f => f.Now).ToArray(); return (two[0], two[1]); }
    private static SKPoint Mid(SKPoint a, SKPoint b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);

    private async Task MoveTwoFingers(bool control)
    {
        var (a, b) = Pair();
        var ratio = Distance(a, b) / _startDistance;
        var mid = Mid(a, b);
        var (dx, dy) = (mid.X - _startMid.X, mid.Y - _startMid.Y);
        if (_twoMode == ' ')
        {
            if (Math.Abs(ratio - 1) > 0.08f) _twoMode = 'z';
            else if (MathF.Sqrt(dx * dx + dy * dy) > Slop) _twoMode = _zoom > 1.01f || !control ? 'p' : 's';
            else return;
        }
        if (_twoMode == 'z')
        {
            // Le point entre les deux doigts reste sous les doigts pendant le zoom.
            var zoom = Math.Clamp(_startZoom * ratio, 1, 6);
            var k = zoom / _startZoom;
            var (cx, cy) = (_canvas.CanvasSize.Width / 2, _canvas.CanvasSize.Height / 2);
            _offsetX = (_startOffsetX - (_startMid.X - cx)) * k + (_startMid.X - cx) + dx;
            _offsetY = (_startOffsetY - (_startMid.Y - cy)) * k + (_startMid.Y - cy) + dy;
            _zoom = zoom;
            _canvas.InvalidateSurface();
        }
        else if (_twoMode == 'p')
        {
            (_offsetX, _offsetY) = (_startOffsetX + dx, _startOffsetY + dy);
            _canvas.InvalidateSurface();
        }
        else if (ToRemote(mid) is { } r)
        {
            // Défilement : 120 par cran, comme une molette ; les doigts qui descendent font remonter la page.
            var steps = (int)((dy - _scrolled) / 40);
            if (steps == 0) return;
            _scrolled += steps * 40;
            await Mouse(MouseKind.Move, r);
            await Mouse(MouseKind.Wheel, r, delta: (short)Math.Clamp(steps * 120, short.MinValue, short.MaxValue));
        }
    }

    // ---------------------------------------------------------------- clavier

    private async Task Key(ushort vk, ushort scan, bool extended = false)
    {
        if (!Allows(SessionPermissions.ControlInput)) return;
        await _session.SendKeyAsync(new KeyMessage(scan, vk, extended, true));
        await _session.SendKeyAsync(new KeyMessage(scan, vk, extended, false));
    }

    private void OnKeyboard()
    {
        if (!Allows(SessionPermissions.ControlInput)) { Notice("Cet ordinateur ne vous accorde pas le clavier."); return; }
        _special.IsVisible = true;
        _keys.Focus();
    }

    /// <summary>
    /// Le clavier du téléphone écrit dans un champ invisible qui contient toujours deux espaces : ce qui s'ajoute part
    /// en texte, une suppression devient la touche Retour arrière. Ainsi les accents et les claviers d'autres langues passent tels quels.
    /// </summary>
    private async void OnKeysChanged(object? sender, TextChangedEventArgs e)
    {
        if (_resettingKeys) return;
        var text = e.NewTextValue ?? "";
        if (text.Length < Sentinel.Length) await Key(0x08, 0x0E);
        else if (text.Length > Sentinel.Length)
        {
            var added = text.StartsWith(Sentinel, StringComparison.Ordinal) ? text[Sentinel.Length..] : text.Trim();
            if (added.Length > 0 && Allows(SessionPermissions.ControlInput)) await _session.TypeTextAsync(added);
        }
        _resettingKeys = true;
        _keys.Text = Sentinel;
        _keys.CursorPosition = Sentinel.Length;
        _resettingKeys = false;
    }

    // ---------------------------------------------------------------- commandes

    private async void OnScreens()
    {
        if (_session.Screen is not { Monitors.Length: > 1 } screen) { Notice("Cet ordinateur n'a qu'un écran."); return; }
        var titles = screen.Titles();
        var choices = titles.Append("tous les écrans").ToArray();
        var choice = await DisplayActionSheet("Écran affiché", "annuler", null, choices);
        if (choice is null || choice == "annuler") return;
        var index = Array.IndexOf(choices, choice);
        int? monitor = index == titles.Length ? -1 : screen.Monitors[index].Id;
        (_zoom, _offsetX, _offsetY) = (1, 0, 0);
        await _session.SetViewAsync(new ViewSettings(monitor, QualityMode.Auto, 30));
    }

    private async void OnShield()
    {
        if (!Allows(SessionPermissions.ControlInput)) { Notice("Il faut le droit clavier et souris pour le verrou PerrScale."); return; }
        if (_desktop is { CanShield: false }) { Notice("Le verrou PerrScale n'est pas proposé sur cet ordinateur : il doit l'avoir accepté sur son accueil."); return; }
        if (_desktop?.Shielded == true)
        {
            if (await DisplayAlert("Verrou PerrScale", "Lever l'écran de verrouillage ? La personne devant l'ordinateur pourra s'en servir.", "lever", "annuler")) await _session.ShieldAsync(false);
            return;
        }
        var choice = await DisplayActionSheet("Verrou PerrScale", "annuler", null, "afficher le verrou", "afficher l'écran de mise à jour", _desktop?.ShieldWatching == true ? "arrêter la garde" : "activer la garde");
        switch (choice)
        {
            case "afficher le verrou": await _session.ShieldAsync(true); break;
            case "afficher l'écran de mise à jour": await _session.ShieldAsync(true, ShieldStyle.Update); break;
            case "activer la garde": await _session.WatchInputAsync(true); break;
            case "arrêter la garde": await _session.WatchInputAsync(false); break;
        }
    }

    private async void OnMonitors()
    {
        if (!Allows(SessionPermissions.ControlInput)) { Notice("Il faut le droit clavier et souris pour commander les moniteurs."); return; }
        var screens = _screenPower?.Screens.Where(s => s.State != ScreenState.Unknown).ToArray() ?? [];
        if (screens.Length == 0) { Notice("Aucun moniteur de cet ordinateur ne dit s'il est allumé : ils ne se commandent pas à distance."); return; }
        var titles = _session.Screen?.Monitors.ToDictionary(m => m.Name, m => m.Label ?? m.Name) ?? [];
        string Label(ScreenPower s) => $"{(s.State == ScreenState.On ? "éteindre" : "rallumer")} : {titles.GetValueOrDefault(s.Name, s.Name)}";
        var choices = screens.Select(Label).ToList();
        if (screens.Length > 1) { choices.Add("éteindre tous les moniteurs"); choices.Add("rallumer tous les moniteurs"); }
        var choice = await DisplayActionSheet("Moniteurs", "annuler", null, [.. choices]);
        if (choice is null || choice == "annuler") return;
        if (choice == "éteindre tous les moniteurs") { await _session.SetScreenPowerAsync(null, false); return; }
        if (choice == "rallumer tous les moniteurs") { await _session.SetScreenPowerAsync(null, true); return; }
        var target = screens[choices.IndexOf(choice)];
        await _session.SetScreenPowerAsync(target.Name, target.State != ScreenState.On);
    }

    private async void OnMore()
    {
        var options = new List<string>();
        if (Allows(SessionPermissions.ControlInput)) options.Add("Ctrl+Alt+Suppr");
        if (Allows(SessionPermissions.Power)) options.AddRange(["verrouiller Windows", "mettre en veille", "redémarrer", "éteindre"]);
        if (_zoom > 1) options.Add("revenir à l'écran entier");
        var choice = await DisplayActionSheet(_name, "annuler", "se déconnecter", [.. options]);
        switch (choice)
        {
            case "Ctrl+Alt+Suppr": await _session.PowerAsync(PowerAction.SecureAttention); break;
            case "verrouiller Windows": await _session.PowerAsync(PowerAction.Lock); break;
            case "mettre en veille": if (await Confirm("Mettre en veille", "Il ne répondra plus jusqu'à son réveil.")) await _session.PowerAsync(PowerAction.Sleep); break;
            case "redémarrer": if (await Confirm("Redémarrer", "Le travail non enregistré sera perdu.")) await _session.PowerAsync(PowerAction.Restart); break;
            case "éteindre": if (await Confirm("Éteindre", "Le travail non enregistré sera perdu. Il faudra le réveil par le réseau pour le rallumer.")) await _session.PowerAsync(PowerAction.Shutdown); break;
            case "revenir à l'écran entier": (_zoom, _offsetX, _offsetY) = (1, 0, 0); _canvas.InvalidateSurface(); break;
            case "se déconnecter": await Navigation.PopAsync(); break;
        }
    }

    private Task<bool> Confirm(string action, string detail) => DisplayAlert($"{action} {_name} ?", detail, action.ToLowerInvariant(), "annuler");
}
