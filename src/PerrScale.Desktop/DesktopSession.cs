using System.Diagnostics;
using System.Text;
using PerrScale.Core.Files;
using PerrScale.Core.Protocol;
using PerrScale.Core.Rendering;
using PerrScale.Core.Transport;
using PerrScale.Desktop.Capture;

namespace PerrScale.Desktop;

/// <summary>Accès au bureau pour une session distante. Les droits ont déjà été vérifiés par l'appelant (PermissionGate).</summary>
public interface IDesktopSession : IAsyncDisposable
{
    void Start();
    ValueTask HandleAsync(MessageType type, ReadOnlyMemory<byte> body);
}

public sealed record DesktopSessionOptions
{
    public IFileAccess FileAccess { get; init; } = new CurrentUserFileAccess();

    /// <summary>Envoi de Ctrl+Alt+Suppr ; fourni uniquement par le service.</summary>
    public Action? SecureAttention { get; init; }

    /// <summary>Remplace le comportement par défaut des actions d'alimentation (mode service).</summary>
    public Action<PowerAction>? Power { get; init; }

    /// <summary>Aide de déverrouillage : ne montre et ne commande que l'écran de connexion, jamais le bureau ni une demande UAC.</summary>
    public bool LockScreenOnly { get; init; }
    public uint FirstFrameId { get; init; }

    /// <summary>Affiche (vrai) ou lève (faux) l'écran de verrouillage PerrScale ; renvoie un message en cas d'échec. Absent en mode service.</summary>
    public Func<ShieldRequest, string?>? Shield { get; init; }

    /// <summary>Active ou arrête la garde, qui affiche cet écran au premier contact avec le clavier ou la souris physiques ; renvoie un message en cas de refus.</summary>
    public Func<bool, string?>? WatchInput { get; init; }
    public Func<bool>? WatchingInput { get; init; }

    /// <summary>Ouvre un script dans une fenêtre visible de l'utilisateur. Le service le lance sous le compte de l'utilisateur, jamais sous SYSTEM.</summary>
    public ScriptLauncher RunScript { get; init; } = ScriptLaunch.Start;
}

public sealed class DesktopSession : IDesktopSession
{
    private const int RefineDelayMs = 450;
    private readonly SendMessage _send;
    private readonly DesktopSessionOptions _options;
    private readonly QualityController _quality = new();
    private readonly FileServer _files;
    private readonly RenderServer _renderServer;
    private readonly AutoResetEvent _acked = new(false);
    private readonly Thread _supervisor;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _settingsGate = new();
    private ViewSettings _settings = new(null, QualityMode.Auto, 30);
    private InputInjector? _input;
    private ClipboardSync? _clipboard;
    private volatile bool _stop, _viewChanged;
    private DesktopState? _reported;
    private int _unlocking;
    private PerfMonitor? _perf;
    private ActivityMonitor? _activity;
    private ScreenPowerMonitor? _screenPower;
    private uint _frameId;

    public DesktopSession(SendMessage send, DesktopSessionOptions? options = null)
    {
        _send = send;
        _options = options ?? new DesktopSessionOptions();
        _frameId = _options.FirstFrameId;
        _files = new FileServer(send, _options.FileAccess);
        _renderServer = new RenderServer(_options);
        _supervisor = new Thread(Supervise) { IsBackground = true, Name = "PerrScale capture" };
    }

    public void Start()
    {
        _input = new InputInjector(_options.LockScreenOnly ? OnLogonScreen : null);
        if (!_options.LockScreenOnly) _clipboard = new ClipboardSync(c => Post(Lane.Bulk, MessageType.Clipboard, c.Write()));
        _supervisor.Start();
    }

    public async ValueTask HandleAsync(MessageType type, ReadOnlyMemory<byte> body)
    {
        if (_options.LockScreenOnly && type is not (MessageType.ViewSettings or MessageType.FrameAck or MessageType.Mouse or MessageType.Key or MessageType.ReleaseKeys or MessageType.TypeText or MessageType.Unlock)) return;
        switch (type)
        {
            case MessageType.ViewSettings:
                var settings = Json.Read<ViewSettings>(body.Span);
                lock (_settingsGate)
                {
                    _viewChanged |= settings.MonitorId != _settings.MonitorId;
                    _settings = settings;
                }
                _quality.Configure(settings.Quality, settings.MaxFps);
                break;
            case MessageType.FrameAck when body.Length == 4:
                _quality.Acked(BitConverter.ToUInt32(body.Span), _clock.ElapsedMilliseconds);
                _acked.Set();
                break;
            case MessageType.Mouse: _input?.Mouse(MouseMessage.Read(body.Span)); break;
            case MessageType.Key: _input?.Key(KeyMessage.Read(body.Span)); break;
            case MessageType.ReleaseKeys: _input?.ReleaseAll(); break;
            case MessageType.TypeText when body.Length <= 64 * 1024: _input?.TypeText(Encoding.UTF8.GetString(body.Span)); break;
            case MessageType.Clipboard: _clipboard?.Set(ClipboardContent.Read(body.Span)); break;
            case MessageType.Unlock: _ = UnlockAsync(Json.Read<UnlockRequest>(body.Span).Secret); break;
            case MessageType.Shield when _options.Shield is { } shield:
                var wanted = Json.Read<ShieldRequest>(body.Span);
                _input?.ReleaseAll();
                var refusal = await Task.Run(() => shield(wanted)); // attend l'affichage : pas sur le fil de réception
                await _send(Lane.Control, MessageType.ShieldResult, Json.Write(new ShieldResult(wanted.On, refusal is null, refusal)));
                break;
            case MessageType.ShieldWatch when _options.WatchInput is { } watchInput:
                if (watchInput(Json.Read<ShieldWatchRequest>(body.Span).On) is { } declined) await _send(Lane.Control, MessageType.ShieldResult, Json.Write(new ShieldResult(true, false, declined)));
                break;
            case MessageType.PowerRequest: await PowerAsync(Json.Read<PowerRequest>(body.Span).Action); break;
            case MessageType.HealthRequest: _ = Task.Run(ReportHealthAsync); break;
            case MessageType.PerfRequest:
                // Un relevé par seconde, seulement tant que le contrôleur garde l'écran des performances ouvert.
                var watch = body.Length == 1 && body.Span[0] == 1;
                Interlocked.Exchange(ref _perf, watch ? new PerfMonitor(s => { if (!Post(Lane.Bulk, MessageType.PerfReport, Json.Write(s))) throw new IOException(); }) : null)?.Dispose();
                break;
            case MessageType.ActivityRequest:
                Interlocked.Exchange(ref _activity, new ActivityMonitor(r => { if (!Post(Lane.Bulk, MessageType.ActivityReport, Json.Write(r))) throw new IOException(); }))?.Dispose();
                break;
            case MessageType.ScreenPowerRequest:
                Interlocked.Exchange(ref _screenPower, new ScreenPowerMonitor(r => { if (!Post(Lane.Bulk, MessageType.ScreenPowerReport, Json.Write(r))) throw new IOException(); }))?.Dispose();
                break;
            case MessageType.ScreenPowerSet:
                var command = Json.Read<ScreenPowerCommand>(body.Span);
                var error = Volatile.Read(ref _screenPower) is { } running ? await running.SetAsync(command) : await Task.Run(() => ScreenPowerProbe.Set(command.Name, command.On));
                await _send(Lane.Control, MessageType.ScreenPowerSetResult, Json.Write(new ScreenPowerCommandResult(command.Name, command.On, error)));
                break;
            case MessageType.RenderLaunch:
                var launch = Json.Read<RenderLaunch>(body.Span);
                var failure = ScriptLaunch.Run(launch, _options);
                await _send(Lane.Control, MessageType.RenderLaunched, Json.Write(new RenderLaunched(launch.Folder, failure is null, failure)));
                break;
            case MessageType.RenderServe:
                var serve = Json.Read<ServeRequest>(body.Span);
                // À part : vérifier les fichiers reçus peut prendre du temps, et le suivi du rendu continue pendant ce temps.
                _ = Task.Run(async () =>
                {
                    var reply = _renderServer.Handle(serve);
                    try { await _send(Lane.Control, MessageType.RenderServed, Json.Write(reply)); } catch (IOException) { }
                });
                break;
            case MessageType.FileRequest or MessageType.FileChunk or MessageType.FileAck: await _files.HandleAsync(type, body); break;
        }
    }

    private async Task ReportHealthAsync()
    {
        try { await _send(Lane.Bulk, MessageType.HealthReport, Json.Write(await HealthProbe.ReadAsync())); }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task PowerAsync(PowerAction action)
    {
        string? error = null;
        try
        {
            if (action == PowerAction.SecureAttention && _options.SecureAttention is { } sas) sas();
            else if (_options.Power is { } power) power(action);
            else PowerControl.Execute(action);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or NotSupportedException or InvalidOperationException) { error = e.Message; }
        await _send(Lane.Control, MessageType.PowerResult, Json.Write(new PowerResult(action, error is null, error)));
    }

    // ---------------------------------------------------------------- déverrouillage

    /// <summary>Seul le service accède à l'écran de connexion : en mode portable, rien n'est jamais saisi.</summary>
    private bool OnLogonScreen()
    {
        using var desktop = InputDesktop.Open();
        return desktop is { IsSecure: true } && WindowsLock.IsActive();
    }

    private async Task UnlockAsync(string secret)
    {
        if (_input is not { } input || Interlocked.Exchange(ref _unlocking, 1) != 0) return; // un essai à la fois
        try
        {
            input.ReleaseAll();
            var refusal = _options.SecureAttention is null && OnLogonScreen() && WindowsLock.NeedsSecureAttention()
                ? "Cet ordinateur exige Ctrl+Alt+Suppr avant le mot de passe : seul le service PerrScale installé peut l'envoyer." : null;
            if ((refusal ?? await UnlockSequence.RunAsync(new LogonScreen(this, input), secret)) is { } error)
                await _send(Lane.Control, MessageType.UnlockFailed, Json.Write(new UnlockFailed(error)));
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally { Volatile.Write(ref _unlocking, 0); }
    }

    private sealed class LogonScreen(DesktopSession session, InputInjector input) : IUnlockTarget
    {
        private const ushort Back = 0x08, Enter = 0x0D, Control = 0x11, Space = 0x20, A = 0x41;
        public bool Locked => session.OnLogonScreen();
        public void Wake()
        {
            if (session._options.SecureAttention is { } attention && WindowsLock.NeedsSecureAttention()) attention();
            else input.Press(session.OnLogonScreen, Space);
        }
        public void Clear() { input.Press(session.OnLogonScreen, Control, A); input.Press(session.OnLogonScreen, Back); }
        public void Type(string secret) => input.TypeText(secret, session.OnLogonScreen);
        public void Submit() => input.Press(session.OnLogonScreen, Enter);
        public Task Pause(int milliseconds) => Task.Delay(milliseconds);
    }

    private bool Post(Lane lane, MessageType type, ReadOnlyMemory<byte> body)
    {
        try { _send(lane, type, body).AsTask().GetAwaiter().GetResult(); return true; }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { _stop = true; return false; }
    }

    private void Report(DesktopStatus status, string? message = null, bool shielded = false)
    {
        var state = new DesktopState(status, message, status == DesktopStatus.Locked && WindowsLock.IsActive()) { CanShield = _options.Shield is not null, Shielded = shielded, ShieldWatching = _options.WatchingInput?.Invoke() == true };
        if (_reported == state) return;
        _reported = state;
        Post(Lane.Control, MessageType.DesktopState, Json.Write(state));
    }

    // ---------------------------------------------------------------- capture

    /// <summary>Un fil neuf par bureau Windows : un fil ayant déjà servi à dessiner ne peut plus en changer de façon fiable.</summary>
    private void Supervise()
    {
        while (!_stop)
        {
            if (_options.LockScreenOnly && !OnLogonScreen()) { Report(DesktopStatus.Normal); Thread.Sleep(200); continue; }
            var thread = new Thread(CaptureOnInputDesktop) { IsBackground = true, Name = "PerrScale capture (bureau)" };
            thread.Start();
            thread.Join();
        }
    }

    private void CaptureOnInputDesktop()
    {
        using var desktop = InputDesktop.Open();
        if (desktop is null || !desktop.Attach())
        {
            Report(DesktopStatus.SecureUnavailable, WindowsLock.IsActive()
                ? "Cet ordinateur est verrouillé. Pour le déverrouiller à distance, il faut avoir activé « déverrouillage à distance » sur l'accueil de son PerrScale avant qu'il se verrouille."
                : "Windows affiche une demande d'autorisation sur cet ordinateur. Quelqu'un doit y répondre sur place, sauf si le service PerrScale y est installé.");
            Thread.Sleep(400);
            return;
        }
        Native.SetThreadDpiAwarenessContext(Native.DPI_AWARENESS_PER_MONITOR_V2);
        Report(desktop.IsSecure ? DesktopStatus.Locked : DesktopStatus.Normal, shielded: desktop.IsShield);
        try { CaptureLoop(desktop.Name); }
        catch (CaptureLostException) { Thread.Sleep(150); }
        catch (SharpGen.Runtime.SharpGenException) { Thread.Sleep(150); }
    }

    private void CaptureLoop(string desktopName)
    {
        var monitors = Monitors.Enumerate();
        if (monitors.Length == 0) { Thread.Sleep(500); return; } // aucun écran actif pour l'instant
        int? wanted;
        lock (_settingsGate) { wanted = _settings.MonitorId; _viewChanged = false; }
        var view = wanted == Monitors.AllMonitors ? Monitors.VirtualScreen()
            : monitors.FirstOrDefault(m => m.Id == wanted) ?? monitors.FirstOrDefault(m => m.Primary) ?? monitors[0];

        using var capturer = ScreenCapturer.Create(view);
        if (_input is { } input) input.View = view;
        if (!Post(Lane.Control, MessageType.ScreenInfo, Json.Write(new ScreenInfo(Monitors.WithLabels(monitors), view.Id)))) return;

        _quality.Reset();
        var cursor = new CursorCapture();
        var dirty = new TileMap(view.Width, view.Height);
        dirty.MarkAll();
        // Pour chaque tuile : dernier changement et envoi en qualité maximale ou non.
        var changedAt = new long[dirty.Columns * dirty.Rows];
        var refined = new bool[changedAt.Length];
        long nextCheck = 0, lastFrame = 0;
        var first = true;

        while (!_stop && !_viewChanged)
        {
            var now = _clock.ElapsedMilliseconds;
            if (now >= nextCheck)
            {
                nextCheck = now + 250;
                using var current = InputDesktop.Open();
                if (current is null || current.Name != desktopName) return;
                Report(current.IsSecure ? DesktopStatus.Locked : DesktopStatus.Normal, shielded: current.IsShield); // envoyé seulement si quelque chose a changé : demande UAC ou écran de connexion, garde
                if (_options.LockScreenOnly && !WindowsLock.IsActive()) return;
                if (!Monitors.Enumerate().SequenceEqual(monitors)) return;
            }
            SendCursor(cursor, view);
            if (!_quality.CanSend) { _acked.WaitOne(20); continue; }

            int fps;
            lock (_settingsGate) fps = Math.Clamp(_settings.MaxFps, 1, 60);
            var pause = lastFrame + 1000 / fps - now;
            if (pause > 1) { Thread.Sleep((int)Math.Min(pause, 33)); if (pause > 33) continue; }

            capturer.Capture(first ? 500 : 25, dirty);
            first = false;
            now = _clock.ElapsedMilliseconds;
            if (dirty.Any)
            {
                var level = _quality.Level;
                for (var y = 0; y < dirty.Rows; y++)
                for (var x = 0; x < dirty.Columns; x++)
                    if (dirty[x, y]) { changedAt[y * dirty.Columns + x] = now; refined[y * dirty.Columns + x] = false; }
                if (!SendFrame(capturer.Frame, view, dirty.ToAreas(), level)) return;
                dirty.Clear();
                lastFrame = now;
            }
            else if (_quality.InFlight == 0)
            {
                // Lien libre et image stable : repasser les zones compressées en haute qualité, par petits lots.
                var budget = 40;
                var batch = new TileMap(view.Width, view.Height);
                for (var i = 0; i < refined.Length && budget > 0; i++)
                {
                    if (refined[i] || now - changedAt[i] < RefineDelayMs) continue;
                    refined[i] = true;
                    batch[i % dirty.Columns, i / dirty.Columns] = true;
                    budget--;
                }
                if (budget < 40 && !SendFrame(capturer.Frame, view, batch.ToAreas(), FrameEncoder.Refined)) return;
            }
        }
    }

    private bool SendFrame(FrameBuffer frame, MonitorInfo view, List<Area> areas, EncodingLevel level)
    {
        var rects = FrameEncoder.Encode(frame, areas, level);
        var id = ++_frameId;
        _quality.Sent(id, _clock.ElapsedMilliseconds);
        return Post(Lane.Video, MessageType.VideoFrame, new VideoFrame(id, view.Id, view.Width, view.Height, rects).Write());
    }

    private void SendCursor(CursorCapture cursor, MonitorInfo view)
    {
        var (shape, position) = cursor.Poll();
        if (shape is not null) Post(Lane.Control, MessageType.CursorShape, shape.Write());
        if (position is not { } p) return;
        var inside = p.X >= view.X && p.Y >= view.Y && p.X < view.X + view.Width && p.Y < view.Y + view.Height;
        var body = new byte[8];
        BitConverter.TryWriteBytes(body, inside ? p.X - view.X : -1);
        BitConverter.TryWriteBytes(body.AsSpan(4), inside ? p.Y - view.Y : -1);
        Post(Lane.Control, MessageType.CursorPosition, body);
    }

    public async ValueTask DisposeAsync()
    {
        _stop = true;
        _acked.Set();
        if (_supervisor.IsAlive) await Task.Run(() => _supervisor.Join(3000));
        _perf?.Dispose();
        _activity?.Dispose();
        _screenPower?.Dispose();
        _input?.Dispose();
        _clipboard?.Dispose();
        _files.Dispose();
    }
}
