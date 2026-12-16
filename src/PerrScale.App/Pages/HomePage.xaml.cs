using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PerrScale.Core.Identity;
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
        HostNote.Visibility = Show(code is null);
        if (_core.Service is not null)
        {
            HostNoteText.Text = "Le service PerrScale reçoit les connexions, même session verrouillée ou fermée. Connectez-vous avec le mot de passe permanent ou depuis un appareil de confiance.";
            HostNoteAction.Content = "voir les accès";
        }
        else
        {
            HostNoteText.Text = "Cet ordinateur refuse toutes les connexions entrantes.";
            HostNoteAction.Content = "accepter les connexions";
        }

        var sessions = _core.Host.Sessions;
        SessionItems.ItemsSource = sessions.Select(s => new
        {
            s.Id, Name = s.PeerName,
            Detail = $"{DeviceId.Format(s.PeerId)} · {(s.Kind == TransportKind.Direct ? "connexion directe" : "via le relais")} · depuis {s.Since:HH:mm}"
        }).ToList();
        NoSession.Visibility = Show(sessions.Count == 0);
        if (_core.Service is not null) NoSession.Text = "Les sessions reçues par le service sont signalées par la bannière en haut de l'écran.";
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

    private void OnTargetKey(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) OnConnect(sender, e); }

    private void OnConnect(object sender, RoutedEventArgs e)
    {
        var id = DeviceId.Parse(Target.Text);
        var problem = id is null ? "Un identifiant comporte 12 chiffres, par exemple 123 456 789 012."
            : id == _core.DisplayedId ? "C'est l'identifiant de cet ordinateur. Saisissez celui de l'autre machine."
            : _core.Signaling is null ? "Configurez d'abord l'adresse du serveur dans les réglages." : null;
        TargetNote.Text = problem ?? "Saisissez les 12 chiffres affichés sur l'autre ordinateur.";
        TargetNote.SetResourceReference(TextBlock.ForegroundProperty, problem is null ? "Muted" : "Bad");
        if (problem is null) _core.OpenViewer(id!);
    }

    private void OnDisconnect(object sender, RoutedEventArgs e) => _ = _core.Host.DisconnectAsync((int)((Button)sender).Tag);

    public void Dispose() => _core.Changed -= Refresh;
}
