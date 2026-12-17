using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PerrScale.Core.Identity;
using PerrScale.Core.Security;
using PerrScale.Core.Signaling;
using PerrScale.Core.Transport;

namespace PerrScale.App.Pages;

public partial class HomePage : UserControl, IDisposable
{
    private readonly AppCore _core;
    private readonly Action<string> _navigate;

    public HomePage(AppCore core, Action<string> navigate)
    {
        (_core, _navigate) = (core, navigate);
        InitializeComponent();
        Say(TargetHelp);
        _core.Changed += Refresh;
        Refresh();
        ShowShieldImage();
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void Refresh()
    {
        SetupCard.Visibility = Show(_core.Signaling is null);
        IdText.Text = DeviceId.Format(_core.DisplayedId);

        var server = ServerEndpoint.Normalize(_core.Settings.ServerUrl)?.Host ?? "aucun serveur";
        Network.Show(_core.Settings.DeviceName, server, _core.Signaling is { IsConnected: true },
            [.. _core.Settings.Computers.Select(c => (c.Name, State: _core.PresenceOf(c.Id))).OrderBy(c => c.State is PresenceState.Online or PresenceState.Locked ? 0 : 1).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)]);

        var code = _core.HostsConnections ? _core.Host.AccessCode : null;
        CodeSection.Visibility = Show(code is not null);
        CodeText.Text = code ?? "";
        HostNote.Visibility = Show(code is null || _core.Service is not null);
        if (_core.Service is not null)
        {
            HostNoteText.Text = "Le service PerrScale reçoit les connexions, même session verrouillée ou fermée. Connectez-vous avec le mot de passe permanent ou depuis un appareil de confiance. Le code, lui, ne fonctionne que tant que cette fenêtre est ouverte.";
            HostNoteAction.Content = "voir les accès";
        }
        else
        {
            HostNoteText.Text = "Cet ordinateur refuse toutes les connexions entrantes.";
            HostNoteAction.Content = "accepter les connexions";
        }

        var guarded = _core.Settings.Computers.Select(c => (c, Guard: _core.GuardOf(c.Id))).Where(c => c.Guard != PresenceGuard.None)
            .OrderBy(c => c.c.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(c => new { c.c.Id, c.c.Name, State = Ui.Describe(c.Guard) + (_core.PresenceOf(c.c.Id) == PresenceState.Sleeping ? " (en veille)" : "") }).ToList();
        GuardSection.Visibility = Show(guarded.Count > 0);
        GuardedList.ItemsSource = guarded;

        UnlockSection.Visibility = Show(_core.CanOfferUnlock);
        UnlockText.Text = _core.Unlock.Message;
        UnlockAction.Content = _core.Unlock.State switch { UnlockState.On => "désactiver", UnlockState.Refused or UnlockState.Failed => "réessayer", _ => "activer" };
        UnlockAction.IsEnabled = _core.Unlock.State != UnlockState.Asking;

        ShieldSection.Visibility = Show(_core.CanOfferUnlock);
        ActivitySection.Visibility = Show(_core.HostsConnections);
        var shield = _core.HostConfig.Current;
        ShieldText.Text = !shield.ShieldReady
            ? "Protège la session ouverte sans la fermer, sur tous les écrans. Un ordinateur qui contrôle celui-ci ne peut l'afficher que si vous avez d'abord accepté ce mode ici, avec le mot de passe qui le lève."
            : "Accepté. Protège la session ouverte sans la fermer, sur tous les écrans. Il se lève à distance, ou ici avec " + (shield.UnattendedPassword is null ? "le mot de passe que vous avez choisi pour lui." : "le mot de passe permanent de l'accès à distance.");
        ShieldAction.Content = shield.ShieldReady ? "verrouiller maintenant" : "accepter ce mode…";
        ShieldRefuse.Visibility = Show(shield.ShieldReady);
        ShieldUpdateLook.IsChecked = _core.Settings.ShieldAsUpdate;
        ShieldExtrasText.Text = DescribeExtras(_core.Settings.ShieldExtras);
        WatchInput.Visibility = WatchInputNote.Visibility = Show(shield.ShieldReady);
        WatchInput.IsChecked = _core.Shield.Watching;
        WatchInputNote.Text = _core.Shield.Watching
            ? "Active. Vous avez 10 secondes pour vous éloigner après l'avoir cochée ici. Le mot de passe PerrScale ou Windows, saisi sur place, l'arrête."
            : "Seuls le clavier et la souris branchés à cet ordinateur la déclenchent, pas les commandes reçues à distance. Elle s'arrête avec PerrScale.";
        ShieldError.Text = _core.Shield.Error ?? "";
        ShieldError.Visibility = Show(_core.Shield.Error is not null);

        var sessions = _core.Host.Sessions;
        SessionItems.ItemsSource = sessions.Select(s => new
        {
            s.Id, Name = s.PeerName,
            Detail = $"{DeviceId.Format(s.PeerId)} · {(s.Kind == TransportKind.Direct ? "connexion directe" : "via le relais")} · depuis {s.Since:HH:mm}"
        }).ToList();
        NoSession.Visibility = Show(sessions.Count == 0);
        if (_core.Service is not null) NoSession.Text = "Personne n'utilise le code en ce moment. Les sessions reçues par le service sont signalées par la bannière en haut de l'écran.";
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e) => _navigate("settings");
    private void OnCopyId(object sender, RoutedEventArgs e) { Ui.Copy(_core.DisplayedId); Ui.Done(sender, "copié"); }
    private void OnCopyCode(object sender, RoutedEventArgs e) { if (_core.Host.AccessCode is { } c) { Ui.Copy(c, secret: true); Ui.Done(sender, "copié"); } }
    private void OnNewCode(object sender, RoutedEventArgs e) => _core.Host.RegenerateAccessCode();

    private void OnHostNoteAction(object sender, RoutedEventArgs e)
    {
        if (_core.Service is not null) _navigate("access");
        else _core.UpdateSettings(s => s with { AcceptConnections = true });
    }

    private void OnUnlockAction(object sender, RoutedEventArgs e) => _core.SetUnlockWithoutService(_core.Unlock.State != UnlockState.On);

    private async void OnShieldAction(object sender, RoutedEventArgs e)
    {
        if (!_core.HostConfig.Current.ShieldReady) { _core.Shield.AskConsent(null); return; }
        ShieldAction.IsEnabled = false;
        await Task.Run(() => _core.Shield.Set(true, null)); // attend l'affichage de l'écran
        ShieldAction.IsEnabled = true;
    }

    private void OnActivity(object sender, RoutedEventArgs e) =>
        new Windows.ActivityWindow(_core.Settings.DeviceName, () => Desktop.ActivityWatch.Shared.Report()) { Owner = Window.GetWindow(this) }.Show();

    private void OnWatchInput(object sender, RoutedEventArgs e)
    {
        if (_core.Shield.Watch(WatchInput.IsChecked == true, null) is not { } refusal) return;
        WatchInput.IsChecked = false;
        WatchInputNote.Text = refusal;
    }

    private void OnOpenGuarded(object sender, RoutedEventArgs e) => _core.OpenViewer((string)((Button)sender).Tag);

    private static string DescribeExtras(ShieldExtras extras)
    {
        var parts = new List<string>();
        if (extras.ShowApps) parts.Add("les applications ouvertes");
        if (extras is { ShowTasks: true, Tasks.Length: > 0 }) parts.Add(extras.Tasks.Length == 1 ? "1 tâche" : $"{extras.Tasks.Length} tâches");
        if (extras is { ShowProjects: true, Projects.Length: > 0 }) parts.Add(extras.Projects.Length == 1 ? "1 projet" : $"{extras.Projects.Length} projets qui défilent");
        return parts.Count == 0 ? "Affiche l'heure et la date seulement." : "Affiche aussi " + (parts.Count == 1 ? parts[0] : string.Join(", ", parts[..^1]) + " et " + parts[^1]) + ".";
    }

    private void OnShieldExtras(object sender, RoutedEventArgs e) => new Windows.ShieldExtrasWindow(_core) { Owner = Window.GetWindow(this) }.ShowDialog();

    private void OnShieldUpdateLook(object sender, RoutedEventArgs e) => _core.UpdateSettings(s => s with { ShieldAsUpdate = ShieldUpdateLook.IsChecked == true });

    private void OnShieldRefuse(object sender, RoutedEventArgs e) => _core.Shield.Refuse();

    private void ShowShieldImage()
    {
        var custom = ShieldLook.HasCustom(_core.Paths);
        ShieldPreview.Source = ShieldLook.Load(ShieldLook.Background(_core.Paths), 320);
        ShieldBackgroundText.Text = custom ? "Fond : votre image." : "Fond : celui de votre bureau Windows.";
        ShieldImageReset.Visibility = Show(custom);
    }

    private void OnShieldImage(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Fond de l'écran de verrouillage", Filter = "Images|*.jpg;*.jpeg;*.png;*.bmp;*.webp;*.heic;*.tif;*.tiff|Tous les fichiers|*.*" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var error = ShieldLook.Import(_core.Paths, dialog.FileName);
        ShowShieldImage();
        if (error is not null) ShieldBackgroundText.Text = error;
    }

    private void OnShieldImageReset(object sender, RoutedEventArgs e) { ShieldLook.Reset(_core.Paths); ShowShieldImage(); }

    private void OnTargetKey(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) OnConnect(sender, e); }

    private const string TargetHelp = "Saisissez le code affiché sur l'autre ordinateur. Avec un mot de passe permanent, saisissez plutôt son identifiant à 12 chiffres.";

    private void Say(string text, bool problem = false)
    {
        TargetNote.Text = text;
        TargetNote.SetResourceReference(TextBlock.ForegroundProperty, problem ? "Bad" : "Muted");
    }

    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        if (!ConnectButton.IsEnabled) return;
        if (_core.Signaling is not { } signaling) { Say("Configurez d'abord l'adresse du serveur dans les réglages.", problem: true); return; }
        var id = DeviceId.Parse(Target.Text);
        var code = id is null ? AccessCode.Parse(Target.Text) : null;
        if (id is null && code is null) { Say("Saisissez un code de 8 caractères, par exemple ABCD-2345, ou un identifiant de 12 chiffres.", problem: true); return; }
        if (code is not null)
        {
            ConnectButton.IsEnabled = false;
            Say("Recherche de l'ordinateur qui affiche ce code…");
            try { id = await signaling.ResolveCodeAsync(code, CancellationToken.None); }
            catch (SignalingException x) { Say(x.Message, problem: true); return; }
            finally { ConnectButton.IsEnabled = true; }
        }
        if (id == _core.DisplayedId || id == _core.Identity.Id) { Say("Vous êtes sur cet ordinateur : saisissez le code ou l'identifiant de l'autre.", problem: true); return; }
        Say(TargetHelp);
        if (code is not null) Target.Clear(); // il ne resservira pas
        _core.OpenViewer(id!, code);
    }

    private void OnDisconnect(object sender, RoutedEventArgs e) => _ = _core.Host.DisconnectAsync((int)((Button)sender).Tag);

    public void Dispose() => _core.Changed -= Refresh;
}
