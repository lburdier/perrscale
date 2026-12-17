using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PerrScale.App.Windows;
using PerrScale.Core.Rendering;
using PerrScale.Core.Signaling;

namespace PerrScale.App.Pages;

public partial class SettingsPage : UserControl, IDisposable
{
    private readonly AppCore _core;
    private bool _ready;

    public SettingsPage(AppCore core)
    {
        _core = core;
        InitializeComponent();
        var s = core.Settings;
        Server.Text = s.ServerUrl;
        AccessKey.Password = s.AccessKey ?? "";
        SwissToken.Password = s.SwissTransferToken ?? "";
        DeviceName.Text = s.DeviceName;
        Theme.SelectedItem = Theme.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == s.Theme.ToString());
        Direct.IsChecked = s.DirectConnections;
        Accept.IsChecked = s.AcceptConnections;
        Tray.IsChecked = s.CloseToTray;
        Startup.IsChecked = core.Autostart.Enabled;
        CheckUpdates.IsChecked = s.CheckUpdates;
        InstallUpdates.IsChecked = s.InstallUpdates;
        CheckUpdates.IsEnabled = InstallUpdates.IsEnabled = UpdateButton.IsEnabled = UpdateCenter.Configured;
        core.Updates.Changed += Refresh;
        About.Text = $"PerrScale {typeof(AppCore).Assembly.GetName().Version?.ToString(3)} · Données : {core.Paths.Directory}";
        core.Changed += Refresh;
        Refresh();
        _ready = true;
    }

    private void Refresh()
    {
        var wasReady = _ready;
        _ready = false; // on recopie l'état, ce n'est pas un choix de l'utilisateur
        UnlockBox.IsChecked = _core.Settings.UnlockWithoutService;
        _ready = wasReady;
        UnlockBox.IsEnabled = _core.CanOfferUnlock;
        UnlockNote.Text = _core.Service is not null ? "Le service installé permet déjà de déverrouiller cet ordinateur."
            : "Après un redémarrage, quelqu'un doit ouvrir la session Windows une première fois : PerrScale s'ouvre ensuite. Pour y accéder avant, installez le service ci-dessous."
              + (_core.Settings.UnlockWithoutService && _core.CanOfferUnlock ? "\n" + _core.Unlock.Message : "");
        UpdateText.Text = $"Version {UpdateCenter.Current}. {_core.Updates.Message}";
        UpdateButton.Content = _core.Updates.Available is null ? "chercher maintenant" : "installer et redémarrer";
        var installed = _core.Service is not null;
        var outdated = installed && Version.TryParse(_core.Service!.Version, out var v) && v < UpdateCenter.Current;
        ServiceText.Text = installed ? $"Installé (version {_core.Service!.Version}). C'est lui qui reçoit les connexions.{(outdated ? $" Cette application est plus récente ({UpdateCenter.Current}) : mettez-le à jour." : "")}" : "Non installé.";
        ServiceButton.Content = outdated ? "mettre à jour" : installed ? "configurer" : "installer";
        if (ServerEndpoint.Normalize(_core.Settings.ServerUrl) is { } url)
            ServerNote.Text = url.Scheme == "ws"
                ? "Liaison avec le serveur non chiffrée (http). Les sessions restent chiffrées de bout en bout, mais préférez une adresse https en production."
                : _core.Signaling is { IsConnected: true } ? "Connecté." : "";
    }

    private void OnSaveServer(object sender, RoutedEventArgs e)
    {
        var text = Server.Text.Trim();
        if (text.Length > 0 && ServerEndpoint.Normalize(text) is null) { ServerNote.Text = "Adresse non reconnue. Exemple : https://perrscale.mondomaine.fr"; return; }
        ServerNote.Text = "Enregistré.";
        _core.UpdateSettings(s => s with { ServerUrl = text, AccessKey = AccessKey.Password is { Length: > 0 } k ? k : null });
    }

    private void OnImportServer(object sender, RoutedEventArgs e)
    {
        var window = Window.GetWindow(this)!;
        var dialog = new OpenFileDialog { Title = "Importer la configuration du serveur", Filter = "Configuration PerrScale|*.json|Tous les fichiers|*.*" };
        if (dialog.ShowDialog(window) != true) return;
        ServerFile file;
        try { file = ServerFile.Read(dialog.FileName); }
        catch (InvalidDataException x) { ImportNote.Text = x.Message; return; }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { ImportNote.Text = "Lecture impossible : " + x.Message; return; }

        // Changer de serveur rend ce PC injoignable pour ceux qui restent sur l'ancien : jamais sans accord.
        var current = _core.Settings.ServerUrl;
        if (current.Length > 0 && ServerEndpoint.Normalize(current) != ServerEndpoint.Normalize(file.ServerUrl) &&
            !DialogWindow.Confirm(window, "Changer de serveur", $"PerrScale utilisera {file.ServerUrl} à la place de {current}. Les ordinateurs restés sur l'ancien serveur ne pourront plus joindre celui-ci.", "Changer")) return;

        Server.Text = file.ServerUrl;
        AccessKey.Password = file.AccessKey ?? "";
        _core.UpdateSettings(s => s with { ServerUrl = file.ServerUrl, AccessKey = file.AccessKey });
        ImportNote.Text = file.AccessKey is null ? "Serveur importé." : "Serveur importé. La clé est lisible dans le fichier : supprimez-le s'il ne sert plus.";
    }

    private void OnToggle(object sender, RoutedEventArgs e)
    {
        if (_ready) _core.UpdateSettings(s => s with { DirectConnections = Direct.IsChecked == true, AcceptConnections = Accept.IsChecked == true, CloseToTray = Tray.IsChecked == true, CheckUpdates = CheckUpdates.IsChecked == true, InstallUpdates = InstallUpdates.IsChecked == true });
    }

    private void OnStartup(object sender, RoutedEventArgs e) { if (_ready) _core.Autostart.Enabled = Startup.IsChecked == true; }
    private void OnUnlock(object sender, RoutedEventArgs e) { if (_ready) _core.SetUnlockWithoutService(UnlockBox.IsChecked == true); }

    private void OnName(object sender, RoutedEventArgs e)
    {
        var name = DeviceName.Text.Trim();
        if (name.Length > 0 && name != _core.Settings.DeviceName) _core.UpdateSettings(s => s with { DeviceName = name });
    }

    private void OnTheme(object sender, SelectionChangedEventArgs e)
    {
        if (_ready && Theme.SelectedItem is ComboBoxItem item) _core.UpdateSettings(s => s with { Theme = Enum.Parse<ThemeChoice>((string)item.Tag) });
    }

    private async void OnSaveToken(object sender, RoutedEventArgs e)
    {
        var token = SwissToken.Password.Trim();
        if (token.Length == 0)
        {
            _core.UpdateSettings(s => s with { SwissTransferToken = null });
            TokenNote.Text = "Jeton effacé. Le mode rendu utilisera la connexion directe.";
            return;
        }
        TokenNote.Text = "Vérification auprès d'Infomaniak…";
        try
        {
            await new SwissTransferClient(_core.Renders.Http, token).VerifyAsync();
            _core.UpdateSettings(s => s with { SwissTransferToken = token });
            TokenNote.Text = "Jeton accepté et enregistré.";
        }
        catch (SwissTransferException x) { TokenNote.Text = $"Jeton non enregistré. {x.Message}"; }
    }

    private void OnTokenPage(object sender, RoutedEventArgs e) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(SwissTransferClient.TokenPage) { UseShellExecute = true });

    private void OnService(object sender, RoutedEventArgs e) => _core.OpenServiceSetup();

    private async void OnCheckUpdate(object sender, RoutedEventArgs e)
    {
        UpdateButton.IsEnabled = false;
        if (_core.Updates.Available is null) await _core.Updates.CheckAsync(); else await _core.Updates.InstallAsync();
        UpdateButton.IsEnabled = true;
    }

    public void Dispose()
    {
        _core.Changed -= Refresh;
        _core.Updates.Changed -= Refresh;
    }
}
