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

        UnlockSection.Visibility = Show(_core.CanOfferUnlock);
        UnlockText.Text = _core.Unlock.Message;
        UnlockAction.Content = _core.Unlock.State switch { UnlockState.On => "désactiver", UnlockState.Refused or UnlockState.Failed => "réessayer", _ => "activer" };
        UnlockAction.IsEnabled = _core.Unlock.State != UnlockState.Asking;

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
