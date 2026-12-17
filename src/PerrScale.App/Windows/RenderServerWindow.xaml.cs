using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PerrScale.Client;
using PerrScale.Core.Rendering;
using PerrScale.Core.Security;
using PerrScale.Core.Signaling;

namespace PerrScale.App.Windows;

/// <summary>
/// Serveur de rendu : une scène .blend calculée par un autre de ses ordinateurs, sans en prendre le contrôle.
/// La session ouverte ne transporte pas d'écran : seulement les fichiers manquants à l'aller, et les images au retour.
/// </summary>
public partial class RenderServerWindow : Window, ICredentialPrompt
{
    private const SessionPermissions Needed = SessionPermissions.ControlInput | SessionPermissions.FileWrite | SessionPermissions.FileRead;
    private readonly AppCore _core;
    private RemoteSession? _session;
    private CancellationTokenSource? _run;
    private string? _job, _output, _shownFrame;
    private TaskCompletionSource<PasswordAnswer?>? _passwordAnswer;
    private TaskCompletionSource<string?>? _mfaAnswer;
    private int _sceneCheck;
    private bool _closed;

    public RenderServerWindow(AppCore core, string? scene = null)
    {
        _core = core;
        InitializeComponent();
        App.ThemeTitleBar(this);
        foreach (var computer in core.Settings.Computers.OrderBy(c => core.PresenceOf(c.Id) is PresenceState.Online or PresenceState.Locked ? 0 : 1).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase))
            Computer.Items.Add(new ComboBoxItem { Content = $"{computer.Name} · {Presence(core.PresenceOf(computer.Id))}", Tag = computer });
        if (Computer.Items.Count == 0)
        {
            Problem.Text = "Aucun ordinateur enregistré : connectez-vous une première fois à celui qui calculera.";
            RenderButton.IsEnabled = false;
        }
        else Computer.SelectedIndex = 0;
        if (scene is not null) SetScene(scene);
        Closed += async (_, _) =>
        {
            _closed = true;
            _run?.Cancel();
            _passwordAnswer?.TrySetResult(null);
            _mfaAnswer?.TrySetResult(null);
            if (_session is { } s) await s.DisposeAsync();
        };
    }

    private static string Presence(PresenceState? state) => state switch
    {
        PresenceState.Online => "en ligne",
        PresenceState.Locked => "verrouillé",
        PresenceState.Sleeping => "en veille",
        _ => "hors ligne"
    };

    private void Ui(Action action) => Dispatcher.BeginInvoke(() => { if (!_closed) action(); });

    // ---------------------------------------------------------------- scène

    private void OnDragOver(object sender, DragEventArgs e) { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && _run is null ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (_run is null && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) SetScene(files[0]);
    }

    private void OnPickScene(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Scène à rendre", Filter = "Scènes Blender|*.blend" };
        if (dialog.ShowDialog(this) == true) SetScene(dialog.FileName);
    }

    private void OnSceneChanged(object sender, RoutedEventArgs e) => CheckScene();
    private void OnSendChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) CheckScene(); }
    private void OnFramesChanged(object sender, SelectionChangedEventArgs e) { if (Range is not null) Range.Visibility = Frames.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed; }

    private void SetScene(string path)
    {
        Scene.Text = path;
        CheckScene();
    }

    /// <summary>Ce qui partira, compté sans rien lire : un dossier trop large se voit avant l'envoi.</summary>
    private async void CheckScene()
    {
        var scene = Scene.Text.Trim();
        var whole = Send.SelectedIndex == 0;
        var check = ++_sceneCheck;
        if (!File.Exists(scene) || !scene.EndsWith(".blend", StringComparison.OrdinalIgnoreCase)) { SceneNote.Text = "Glissez ici un fichier .blend."; return; }
        if (!whole) { SceneNote.Text = $"Seul {Path.GetFileName(scene)} partira ({PerrScale.App.Ui.Size(new FileInfo(scene).Length)}). Pensez à empaqueter les textures dans Blender : Fichier › Données externes › Tout empaqueter."; return; }
        SceneNote.Text = "Examen du dossier…";
        var root = Path.GetDirectoryName(scene)!;
        var (count, size) = await Task.Run(() =>
        {
            try
            {
                var files = new DirectoryInfo(root).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint })
                    .Where(f => !ServeRules.Skipped(f.FullName[(root.TrimEnd('\\').Length + 1)..])).Take(ServeRules.MaxFiles + 1).ToList();
                return (files.Count, files.Sum(f => f.Length));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (0, 0L); }
        });
        if (check != _sceneCheck) return;
        SceneNote.Text = $"Dossier envoyé : {root}, {count} {(count == 1 ? "fichier" : "fichiers")}, {PerrScale.App.Ui.Size(size)}. Seuls les nouveaux ou les modifiés partiront : le PC garde les autres."
            + (count > 2000 || size > 8L << 30 ? " C'est beaucoup : rangez la scène et ses textures dans un dossier à part, ou envoyez la scène seule." : "");
    }

    private sealed record Plan(string Root, string SceneName, IReadOnlyCollection<string>? Only, ServeFrames Frames, int? First, int? Last, ServeDevice Device);

    private Plan? Build()
    {
        var scene = Scene.Text.Trim();
        if (!File.Exists(scene) || !scene.EndsWith(".blend", StringComparison.OrdinalIgnoreCase)) { Problem.Text = "Choisissez une scène .blend de cet ordinateur."; return null; }
        var frames = (ServeFrames)Frames.SelectedIndex;
        int? first = null, last = null;
        if (frames == ServeFrames.Range)
        {
            if (!int.TryParse(First.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var a) || !int.TryParse(Last.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) || a > b)
            { Problem.Text = "Plage d'images invalide : la première doit précéder la dernière."; return null; }
            (first, last) = (a, b);
        }
        var name = Path.GetFileName(scene);
        return new(Path.GetDirectoryName(scene)!, name, Send.SelectedIndex == 0 ? null : [name], frames, first, last, Device.SelectedIndex == 0 ? ServeDevice.Auto : ServeDevice.Cpu);
    }

    // ---------------------------------------------------------------- rendu

    private async void OnRender(object sender, RoutedEventArgs e)
    {
        if (_run is not null) { await StopAsync(); return; }
        Problem.Text = "";
        if (Build() is not { } plan || Computer.SelectedItem is not ComboBoxItem { Tag: SavedComputer computer }) return;
        _run = new CancellationTokenSource();
        var ct = _run.Token;
        (_job, _output, _shownFrame) = (null, null, null);
        SetRunning(true);
        try
        {
            Show(new ServeProgress(ServeStage.Preparing, "Empreintes des fichiers"));
            var hashing = new Throttled(p => Show(new ServeProgress(ServeStage.Preparing, "Empreintes des fichiers", p.Done, p.Total)));
            var files = await Task.Run(() => ServeManifest.Build(plan.Root, plan.Only, Path.Combine(_core.Paths.Directory, "empreintes-rendu.json"), hashing, ct), ct);
            var job = new ServeJob(Path.GetFileNameWithoutExtension(plan.SceneName), plan.SceneName, files, plan.Frames, plan.First, plan.Last, plan.Device);
            if (ServeRules.Check(job) is { } refused) throw new RenderServeException(refused);

            var session = await ConnectAsync(computer, ct);
            var client = new RenderServerClient(session);
            _job = await client.SubmitAsync(job, plan.Root, p => Ui(() => Show(p)), ct);
            _output = Path.Combine(plan.Root, ServeRules.OutputFolder, _job);
            Ui(() => OpenFolder.Visibility = Visibility.Visible);
            await client.FollowAsync(_job, _output, p => Ui(() => Show(p)), ct: ct);
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (OperationCanceledException) { Show(new ServeProgress(ServeStage.Stopped, "Annulé avant le lancement du rendu.")); }
        catch (Exception x) when (x is RenderServeException or IOException or UnauthorizedAccessException or SignalingException or AuthenticationCanceledException)
        {
            if (_closed) return;
            Show(new ServeProgress(ServeStage.Failed, x.Message));
        }
        finally
        {
            _run = null;
            if (!_closed) SetRunning(false);
        }
    }

    private async Task StopAsync()
    {
        RenderButton.IsEnabled = false;
        if (_job is null || _session is null) { _run?.Cancel(); return; } // pas encore lancé : on interrompt l'envoi
        try { await new RenderServerClient(_session).StopAsync(_job); Detail.Text = "Arrêt demandé…"; }
        catch (Exception x) when (x is RenderServeException or IOException) { Problem.Text = x.Message; RenderButton.IsEnabled = true; }
    }

    private void SetRunning(bool running)
    {
        Form.IsEnabled = !running;
        RenderButton.IsEnabled = true;
        RenderButton.Content = running ? "arrêter" : "rendre";
        Deco.SetIcon(RenderButton, running ? "cross" : "play");
        ProgressPanel.Visibility = Visibility.Visible;
        if (!running) AuthPanel.Visibility = Visibility.Collapsed;
    }

    private void Show(ServeProgress p)
    {
        Stage.Text = p.Stage switch
        {
            ServeStage.Preparing => "Préparation",
            ServeStage.Sending => "Envoi des fichiers",
            ServeStage.Starting => "Lancement",
            ServeStage.Rendering => "Rendu en cours",
            ServeStage.Done => "Rendu terminé",
            ServeStage.Failed => "Échec",
            _ => "Rendu arrêté"
        };
        Stage.SetResourceReference(TextBlock.ForegroundProperty, p.Stage switch { ServeStage.Failed => "Bad", ServeStage.Done => "Good", _ => "Ink" });
        Detail.Text = p.Stage == ServeStage.Sending && p.Total > 0 ? $"{p.Message}\n{PerrScale.App.Ui.Size(p.Done)} sur {PerrScale.App.Ui.Size(p.Total)}" : p.Message;
        var finished = p.Stage is ServeStage.Done or ServeStage.Failed or ServeStage.Stopped;
        Bar.IsIndeterminate = !finished && p.Total <= 0;
        Bar.Value = p.Total > 0 ? Math.Min(1, (double)p.Done / p.Total) : finished && p.Stage == ServeStage.Done ? 1 : 0;
        if (p.Devices is { Length: > 0 } devices) Devices.Text = $"Calcul sur : {string.Join(", ", devices.GroupBy(d => d).Select(g => g.Count() > 1 ? $"{g.Count()} × {g.Key}" : g.Key))}";
        if (p.LastFrame is { } frame && frame != _shownFrame) ShowFrame(_shownFrame = frame);
    }

    private void ShowFrame(string path)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad; // le fichier reste libre
            image.UriSource = new Uri(path);
            image.DecodePixelHeight = 520;
            image.EndInit();
            image.Freeze();
            Preview.Source = image;
            PreviewFrame.Visibility = Visibility.Visible;
        }
        catch (Exception e) when (e is NotSupportedException or IOException or FileFormatException or UriFormatException or ArgumentException or InvalidOperationException) { } // EXR et autres formats que Windows ne lit pas
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        if (_output is null) return;
        Directory.CreateDirectory(_output);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_output}\"") { UseShellExecute = true })?.Dispose();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    // ---------------------------------------------------------------- connexion

    private async Task<RemoteSession> ConnectAsync(SavedComputer computer, CancellationToken ct)
    {
        if (_session is { State: SessionState.Connected } open && open.TargetId == computer.Id) return open;
        if (_session is { } old) { _session = null; await old.DisposeAsync(); }
        Show(new ServeProgress(ServeStage.Preparing, $"Connexion à {computer.Name}"));
        var core = _core;
        var session = new RemoteSession(core.Identity, c => core.Signaling?.ConnectAsync(computer.Id, c) ?? throw new SignalingException("Aucun serveur configuré."),
            computer.Id, computer.PublicKey, core.Settings.DeviceName, this) { Watch = false };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingSince = Stopwatch.StartNew();
        session.StateChanged += (state, message) =>
        {
            if (state is SessionState.Authenticating or SessionState.WaitingApproval) waitingSince = Stopwatch.StartNew();
            if (state == SessionState.Connected) ready.TrySetResult();
            else if (state == SessionState.Closed) ready.TrySetException(new IOException(message ?? $"{computer.Name} a refusé la connexion."));
            else if (state == SessionState.WaitingApproval) Ui(() => Show(new ServeProgress(ServeStage.Preparing, $"En attente de l'accord de la personne devant {computer.Name}")));
        };
        _session = session;
        session.Start();
        using (ct.Register(() => ready.TrySetCanceled(ct)))
            while (!ready.Task.IsCompleted)
            {
                // Hors ligne, la session réessaie sans fin : on abandonne au bout d'un moment, sauf pendant une saisie.
                if (session.State is SessionState.Connecting or SessionState.Reconnecting && waitingSince.Elapsed > TimeSpan.FromSeconds(40) && AuthPanel.Visibility != Visibility.Visible)
                    ready.TrySetException(new IOException($"{computer.Name} ne répond pas : il est peut-être éteint, en veille ou hors ligne."));
                await Task.WhenAny(ready.Task, Task.Delay(500, CancellationToken.None));
            }
        await ready.Task;
        if (session.Access is { } access && (access.Permissions & Needed) != Needed)
            throw new RenderServeException($"{computer.Name} n'accorde pas les droits nécessaires : clavier et souris, et fichiers en lecture et en écriture. Changez-les dans son PerrScale, onglet sécurité.");
        return session;
    }

    public async Task<PasswordAnswer?> AskPasswordAsync(string? previousError, bool passwordAvailable, bool approvalAvailable, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<PasswordAnswer?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _ = ct.Register(() => answer.TrySetCanceled());
        await Dispatcher.InvokeAsync(() =>
        {
            _passwordAnswer = answer;
            AskSecret(previousError ?? (passwordAvailable ? "Saisissez le code affiché sur l'autre ordinateur, ou son mot de passe permanent." : "Cet ordinateur demande l'accord de la personne présente."),
                previousError is not null, passwordAvailable, approvalAvailable);
        });
        var result = await answer.Task;
        await Dispatcher.InvokeAsync(() => AuthPanel.Visibility = Visibility.Collapsed);
        return result;
    }

    public async Task<string?> AskMfaAsync(bool previousRejected, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _ = ct.Register(() => answer.TrySetCanceled());
        await Dispatcher.InvokeAsync(() =>
        {
            _mfaAnswer = answer;
            AskSecret(previousRejected ? "Code refusé. Attendez le code suivant dans votre application, puis saisissez-le." : "Saisissez le code à 6 chiffres de votre application d'authentification.", previousRejected, true, false);
        });
        var result = await answer.Task;
        await Dispatcher.InvokeAsync(() => AuthPanel.Visibility = Visibility.Collapsed);
        return result;
    }

    private void AskSecret(string text, bool problem, bool secret, bool approval)
    {
        AuthText.Text = text;
        AuthText.SetResourceReference(TextBlock.ForegroundProperty, problem ? "Bad" : "Ink");
        AuthSecret.Visibility = secret ? Visibility.Visible : Visibility.Collapsed;
        AuthApproval.Visibility = approval ? Visibility.Visible : Visibility.Collapsed;
        AuthPanel.Visibility = Visibility.Visible;
        AuthSecret.Clear();
        if (secret) AuthSecret.Focus();
        AuthPanel.BringIntoView();
    }

    private void OnAuth(object sender, RoutedEventArgs e)
    {
        var secret = AuthSecret.Password;
        if (secret.Length == 0) return;
        if (Interlocked.Exchange(ref _mfaAnswer, null) is { } mfa) { mfa.TrySetResult(secret); return; }
        Interlocked.Exchange(ref _passwordAnswer, null)?.TrySetResult(new PasswordAnswer(secret, false));
    }

    private void OnAuthKey(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) OnAuth(sender, e); }
    private void OnAuthApproval(object sender, RoutedEventArgs e) => Interlocked.Exchange(ref _passwordAnswer, null)?.TrySetResult(new PasswordAnswer(null, true));

    /// <summary>Le calcul des empreintes avance par mégaoctet : l'affichage, lui, suit au plus quelques fois par seconde.</summary>
    private sealed class Throttled(Action<(long Done, long Total)> show) : IProgress<(long Done, long Total)>
    {
        private long _last;
        private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
        public void Report((long Done, long Total) value)
        {
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _last) < 150 && value.Done < value.Total) return;
            Interlocked.Exchange(ref _last, now);
            _ui.BeginInvoke(() => show(value));
        }
    }
}
