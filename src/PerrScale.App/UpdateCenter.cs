using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using PerrScale.App.Windows;
using PerrScale.Core.Updates;

namespace PerrScale.App;

/// <summary>Propose les nouvelles versions publiées sur le dépôt GitHub, vérifie leur signature et remplace l'exécutable.</summary>
public sealed class UpdateCenter
{
    private static readonly string Repository = Metadata("DepotGitHub"), PublicKey = Metadata("CleMiseAJour"), Site = Metadata("SiteMiseAJour");
    public static readonly Version Current = Assembly.GetExecutingAssembly().GetName().Version is { } v ? new(v.Major, v.Minor, v.Build) : new(1, 0, 0);

    private readonly AppCore _core;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(30) };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(20) };
    private bool _busy;

    public UpdateCenter(AppCore core)
    {
        _core = core;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("PerrScale");
        Message = Configured ? "" : "Aucun dépôt GitHub n'est associé à cette version de PerrScale.";
        _timer.Tick += async (_, _) =>
        {
            _timer.Interval = TimeSpan.FromHours(12);
            if (_core.Settings.CheckUpdates) await CheckAsync();
            if (Available is not null && _core.Settings.InstallUpdates && Idle) await InstallAsync();
            else if (Available is not null && _core.Settings.InstallUpdates) _timer.Interval = TimeSpan.FromMinutes(10); // une session est ouverte : on attend
        };
        if (Configured) _timer.Start();
    }

    private static string Metadata(string key) => Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value ?? "";

    public static bool Configured => Repository.Length > 0 && PublicKey.Length > 0;
    public UpdateManifest? Available { get; private set; }
    public string Message { get; private set; }
    public event Action? Changed;

    /// <summary>
    /// Aucune session dans un sens ni dans l'autre, aucun envoi de rendu : redémarrer ne dérange personne. Avec le déverrouillage
    /// sans service, un redémarrage redemanderait l'accord de Windows, peut-être en l'absence de l'utilisateur : on propose seulement.
    /// </summary>
    private bool Idle => _core.Host.Sessions.Count == 0 && _core.Unlock.State != UnlockState.On && _core.Shield is { IsActive: false, Watching: false } && !Application.Current.Windows.OfType<ViewerWindow>().Any() && _core.Renders.Items.All(i => i.Sending is null);

    private void Say(string message) { Message = message; Changed?.Invoke(); }

    public async Task CheckAsync()
    {
        if (!Configured || _busy) return;
        _busy = true;
        try
        {
            Say("Recherche d'une nouvelle version…");
            Available = await new UpdateClient(_http, Repository, PublicKey, Site).CheckAsync(Current);
            Say(Available is { } u ? $"La version {u.Version} est disponible ({Ui.Size(u.Size)}).{(string.IsNullOrWhiteSpace(u.Notes) ? "" : "\n" + u.Notes)}" : "PerrScale est à jour.");
        }
        catch (Exception e) when (e is UpdateException or OperationCanceledException) { Say(e.Message); }
        finally { _busy = false; }
    }

    public async Task InstallAsync()
    {
        if (Available is not { } update || _busy) return;
        _busy = true;
        var executable = Environment.ProcessPath!;
        var download = executable + ".nouveau";
        try
        {
            await new UpdateClient(_http, Repository, PublicKey, Site).DownloadAsync(update, download, new Progress<(long Done, long Total)>(p => { if (_busy) Say($"Téléchargement de la version {update.Version} : {Ui.Size(p.Done)} sur {Ui.Size(p.Total)}"); }));
            SelfReplace.Swap(executable, download);
            // La nouvelle instance attend la fin de celle-ci : deux instances de même identité se déconnecteraient l'une l'autre.
            var start = new ProcessStartInfo(executable) { UseShellExecute = false };
            foreach (var argument in new[] { "--data", _core.Paths.Directory, "--after-update", Environment.ProcessId.ToString() }) start.ArgumentList.Add(argument);
            Process.Start(start)?.Dispose();
            (Application.Current.MainWindow as MainWindow)?.Quit();
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or System.ComponentModel.Win32Exception) { _busy = false; Say($"Mise à jour non installée. {e.Message}"); }
        finally { _busy = false; try { File.Delete(download); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }
}
