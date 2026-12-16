using System.Windows;
using System.Windows.Controls;
using PerrScale.App.Windows;
using PerrScale.Core.Identity;
using PerrScale.Core.Signaling;

namespace PerrScale.App.Pages;

public partial class ComputersPage : UserControl, IDisposable
{
    private readonly AppCore _core;

    public ComputersPage(AppCore core)
    {
        _core = core;
        InitializeComponent();
        _core.Changed += Refresh;
        Refresh();
    }

    private void Refresh()
    {
        Empty.Visibility = _core.Settings.Computers.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Items.ItemsSource = _core.Settings.Computers.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).Select((c, i) =>
        {
            var state = _core.PresenceOf(c.Id);
            var (text, brush) = Ui.Describe(state);
            var reachable = state is PresenceState.Online or PresenceState.Locked;
            return new
            {
                Index = $"[{i + 1:00}]", Computer = c, c.Name, Id = DeviceId.Format(c.Id), State = text, StateBrush = App.Brush(brush), StateIcon = Ui.Icon(state),
                Detail = $"{c.OperatingSystem ?? "Windows"} · {(c.ServiceMode ? "avec service" : "mode portable")}\nDernière connexion : {Ui.Ago(c.LastConnected)}",
                UnlockVisibility = state == PresenceState.Locked ? Visibility.Visible : Visibility.Collapsed, CanUnlock = c.ServiceMode,
                UnlockTip = c.ServiceMode ? "Se connecte et saisit votre mot de passe Windows." : "Windows interdit l'écran de connexion au mode portable : installez le service PerrScale sur cet ordinateur (réglages > service Windows).",
                CanWake = !reachable && c.MacAddresses.Length > 0,
                WakeTip = reachable ? "Cet ordinateur est déjà allumé." : "Envoie un signal de réveil (Wake-on-LAN) sur ce réseau et par vos autres ordinateurs allumés."
            };
        }).ToList();
    }

    private static SavedComputer Computer(object sender) => (SavedComputer)((Button)sender).Tag;

    private void OnControl(object sender, RoutedEventArgs e) => _core.OpenViewer(Computer(sender).Id);

    private void OnUnlock(object sender, RoutedEventArgs e) => _core.OpenViewer(Computer(sender).Id, unlock: true);

    private async void OnWake(object sender, RoutedEventArgs e)
    {
        var computer = Computer(sender);
        var relays = await _core.WakeAsync(computer);
        Notice.Visibility = Visibility.Visible;
        Notice.Text = $"Signal de réveil envoyé à {computer.Name} sur ce réseau"
            + (relays > 0 ? $" et par {relays} autre(s) ordinateur(s) allumé(s)." : ". S'il est sur un autre réseau, un de vos ordinateurs allumés là-bas doit vous avoir comme appareil de confiance.");
    }

    private void OnRename(object sender, RoutedEventArgs e)
    {
        var computer = Computer(sender);
        if (DialogWindow.Ask(Window.GetWindow(this)!, "Renommer", "Nom affiché sur cet ordinateur :", "Renommer", computer.Name) is { } name)
            _core.Remember(computer with { Name = name, Renamed = true });
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        var computer = Computer(sender);
        if (DialogWindow.Confirm(Window.GetWindow(this)!, "Retirer l'ordinateur", $"Retirer {computer.Name} de cette liste ? L'accès n'est pas révoqué sur l'autre ordinateur : pour cela, retirez cet appareil dans ses réglages d'accès.", "Retirer"))
            _core.Forget(computer.Id);
    }

    public void Dispose() => _core.Changed -= Refresh;
}
