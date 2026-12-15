using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Windows;
using PerrScale.App.Pages;
using PerrScale.Core.Identity;
using PerrScale.Core.Security;
using PerrScale.Core.Signaling;
using PerrScale.Host;
using PerrScale.Service;

namespace PerrScale.App.Windows;

/// <summary>Configuration du service, ouverte avec les droits d'administrateur (invite UAC acceptée par l'utilisateur).</summary>
public partial class ServiceSetupWindow : Window
{
    private HostConfigStore? _store;

    public ServiceSetupWindow(AppPaths userPaths)
    {
        InitializeComponent();
        App.ThemeTitleBar(this);
        if (!ServiceInstaller.IsElevated)
        {
            Status.Text = "Cette fenêtre doit être ouverte en tant qu'administrateur, depuis Réglages > Service Windows.";
            InstallButton.IsEnabled = RemoveButton.IsEnabled = Security.IsEnabled = false;
            InstallButton.Content = "installer le service";
            return;
        }

        var alreadyInstalled = ServiceInstaller.IsInstalled;
        ServiceInstaller.PrepareDataDirectory();
        var portable = AppSettings.Load(userPaths.Settings);
        var settings = ServiceSettings.Load();
        Server.Text = settings?.ServerUrl ?? portable.ServerUrl;
        AccessKey.Password = settings?.AccessKey ?? portable.AccessKey ?? "";

        _store = new HostConfigStore(ServicePaths.HostConfig, new DpapiProtector(machineScope: true));
        if (!alreadyInstalled && ReadPortableConfig(userPaths) is { } existing) _store.Update(_ => existing); // reprend les accès déjà configurés
        Security.Bind(_store, Environment.MachineName, service: true);
        Journal.Content = new JournalPage(new AuditLog(ServicePaths.Audit), serviceInstalled: false, embedded: true);
        Closed += (_, _) =>
        {
            Security.Dispose();
            _store.Dispose();
            // Fermeture sans installer : ne rien laisser derrière soi.
            if (!ServiceInstaller.IsInstalled && Directory.Exists(ServicePaths.DataDirectory)) Directory.Delete(ServicePaths.DataDirectory, recursive: true);
        };
        Refresh();
    }

    private static HostConfig? ReadPortableConfig(AppPaths paths)
    {
        if (!File.Exists(paths.HostConfig)) return null;
        try { using var store = new HostConfigStore(paths.HostConfig, new DpapiProtector(machineScope: false)); return store.Current; }
        catch (Exception e) when (e is CryptographicException or InvalidDataException or IOException) { return null; } // UAC validée avec un autre compte
    }

    private void Refresh(string? message = null)
    {
        var status = ServiceInstaller.Status;
        InstallButton.Content = status is null ? "installer le service" : "appliquer et redémarrer";
        RemoveButton.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
        Status.Text = message ?? status switch
        {
            null => "Le service n'est pas installé.",
            ServiceControllerStatus.Running => $"Le service fonctionne. Identifiant : {DeviceId.Format(ServiceInstaller.PublicInfo?.Id)}",
            _ => "Le service est installé mais arrêté."
        };
    }

    private async void OnInstall(object sender, RoutedEventArgs e)
    {
        if (ServerEndpoint.Normalize(Server.Text) is null) { Refresh("Indiquez l'adresse du serveur, par exemple https://perrscale.mondomaine.fr"); return; }
        var config = _store!.Current;
        if (!config.UnattendedEnabled || config.UnattendedPassword is null && config.Trusted.Length == 0)
        {
            Refresh("Activez l'accès non assisté et définissez un mot de passe permanent : sans cela, personne ne pourrait se connecter.");
            return;
        }
        var (server, key, sas) = (Server.Text.Trim(), AccessKey.Password is { Length: > 0 } k ? k : null, Sas.IsChecked == true);
        await RunAsync("Installation en cours…", () =>
        {
            new ServiceSettings(server, key).Save();
            var id = ServiceInstaller.Install(sas);
            return $"Le service fonctionne. Identifiant à utiliser désormais : {DeviceId.Format(id)}";
        });
    }

    private async void OnUninstall(object sender, RoutedEventArgs e)
    {
        if (!DialogWindow.Confirm(this, "Désinstaller le service", "Le service, son mot de passe permanent, ses appareils de confiance et son journal seront supprimés. Cet ordinateur ne sera plus joignable que lorsque PerrScale est ouvert.", "Désinstaller")) return;
        var done = await RunAsync("Désinstallation en cours…", () => { ServiceInstaller.Uninstall(); return ""; });
        if (done) Close();
    }

    private async Task<bool> RunAsync(string progress, Func<string> work)
    {
        IsEnabled = false;
        Status.Text = progress;
        try { Refresh(await Task.Run(work)); return true; }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException or System.ServiceProcess.TimeoutException or CryptographicException)
        {
            Refresh("Échec : " + (e.InnerException?.Message ?? e.Message));
            return false;
        }
        finally { IsEnabled = true; }
    }
}
