using System.IO;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text;
using System.Windows;
using PerrScale.App.Windows;
using PerrScale.Desktop;
using PerrScale.Service;

namespace PerrScale.App;

/// <summary>Un seul exécutable, plusieurs rôles : application portable, service, processus de bureau, configuration du service.</summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        string? Option(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }

        if (args.Contains("--service")) { ServiceBase.Run(new PerrScaleService()); return 0; }

        if (args is [LockScreenHelper.ServiceArgument, var channel, var ownerId]) { ServiceBase.Run(new LockScreenService(channel, int.Parse(ownerId))); return 0; }
        if (args is [LockScreenHelper.WorkerArgument, var lockPipe, var lockOwner])
        {
            try { return Task.Run(() => LockScreenHelper.WorkAsync(lockPipe, int.Parse(lockOwner))).GetAwaiter().GetResult(); }
            catch (Exception e) when (e is IOException or System.TimeoutException or UnauthorizedAccessException or InvalidDataException) { return 1; }
        }
        if (args is [LockScreenHelper.SetupArgument, var setupPipe, var setupOwner])
        {
            try { LockScreenHelper.Setup(setupPipe, int.Parse(setupOwner)); return 0; }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException or System.ServiceProcess.TimeoutException)
            {
                MessageBox.Show("Le déverrouillage à distance a rencontré un problème. " + e.Message, "PerrScale", MessageBoxButton.OK, MessageBoxImage.Error);
                return 1;
            }
        }

        var app = new App();
        app.InitializeComponent();
        if (args is [ScreenShield.Argument, _, _, _, _, _, _]) return ShieldScreen.Run(app, args);
        if (Option("--worker") is { } pipe) return RunWorker(app, pipe);

        app.DispatcherUnhandledException += (_, e) =>
        {
            e.Handled = true;
            MessageBox.Show(e.Exception.Message, "PerrScale", MessageBoxButton.OK, MessageBoxImage.Error);
        };
        var paths = AppPaths.Resolve(Option("--data"));
        if (args.Contains("--service-setup"))
        {
            App.ApplyTheme(ThemeChoice.System);
            app.ShutdownMode = ShutdownMode.OnLastWindowClose;
            new ServiceSetupWindow(paths).Show();
            return app.Run();
        }

        // Relancé par une mise à jour : laisser l'ancienne instance se fermer avant de prendre sa place.
        if (int.TryParse(Option("--after-update"), out var previous))
        {
            try { using var p = System.Diagnostics.Process.GetProcessById(previous); p.WaitForExit(15_000); } catch (ArgumentException) { /* déjà fermée */ }
        }
        Core.Updates.SelfReplace.Clean(Environment.ProcessPath!);

        // Deux instances avec la même identité se déconnecteraient mutuellement du serveur.
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(paths.Directory.ToUpperInvariant())))[..16];
        using var activate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PerrScale.Show." + key, out var isFirst);
        var hidden = args.Contains(Autostart.HiddenArgument);
        if (!isFirst)
        {
            if (!hidden) { Ui.ShareForeground(); activate.Set(); }
            return 0;
        }

        var core = new AppCore(paths);
        App.ApplyTheme(core.Settings.Theme);
        var window = new MainWindow(core);
        ThreadPool.RegisterWaitForSingleObject(activate, (_, _) => app.Dispatcher.BeginInvoke(window.Reveal), null, Timeout.Infinite, false);
        core.Start();
        if (!hidden) window.Show(); // ouverte avec Windows : l'icône près de l'horloge signale sa présence
        if (Option("--connect") is { } target && Core.Identity.DeviceId.Parse(target) is { } id) core.OpenViewer(id);
        app.Run();
        // Les sessions sont fermées proprement, sans bloquer la sortie si le réseau ne répond plus.
        Task.Run(async () => await core.DisposeAsync()).Wait(TimeSpan.FromSeconds(4));
        return 0;
    }

    private static int RunWorker(App app, string pipe)
    {
        App.ApplyTheme(ThemeChoice.Dark);
        var indicator = new BannerIndicator(app.Dispatcher);
        _ = Task.Run(async () =>
        {
            try { await Worker.RunAsync(pipe, indicator); }
            catch (Exception e) when (e is IOException or System.TimeoutException or UnauthorizedAccessException) { }
            finally { _ = app.Dispatcher.BeginInvoke(() => app.Shutdown()); }
        });
        return app.Run();
    }
}
