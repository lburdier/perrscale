using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using PerrScale.Client;
using PerrScale.Core.Files;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;

namespace PerrScale.App.Windows;

public sealed class TransferItem(string name) : INotifyPropertyChanged
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _done, _total;

    public string Name { get; } = name;
    public CancellationTokenSource Cancel { get; } = new();
    public double Percent => _total == 0 ? (Running ? 0 : 100) : 100.0 * _done / _total;
    public string Status { get; private set; } = "En attente";
    public bool Running { get; private set; } = true;
    public event PropertyChangedEventHandler? PropertyChanged;

    public void Report(long done, long total)
    {
        if (!Running) return;
        if (_done == 0) _clock.Restart();
        (_done, _total) = (done, total);
        var speed = done / Math.Max(0.5, _clock.Elapsed.TotalSeconds);
        Status = $"{Ui.Size(done)} sur {Ui.Size(total)} · {Ui.Size((long)speed)}/s";
        Notify();
    }

    public void Finish(string status, bool ok)
    {
        Running = false;
        Status = status;
        if (ok) _done = _total;
        Notify();
    }

    private void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}

/// <summary>Deux volets, cet ordinateur et l'ordinateur distant, avec une file de transferts.</summary>
public partial class FilesWindow : Window
{
    private const int MaxFiles = 20_000;
    private readonly RemoteSession _session;
    private readonly FileServer _localServer;
    private readonly FileClient _localClient;
    private readonly ObservableCollection<TransferItem> _transfers = [];
    private readonly SemaphoreSlim _queue = new(2); // deux fichiers à la fois : rapide sans étouffer l'image

    public FilesWindow(RemoteSession session, string computer)
    {
        _session = session;
        InitializeComponent();
        App.ThemeTitleBar(this);
        Title = $"Fichiers - {computer}";
        Transfers.ItemsSource = _transfers;

        // Le volet local passe par le même moteur que le volet distant, relié en boucle.
        FileServer? server = null;
        _localClient = new FileClient((_, type, body) => server!.HandleAsync(type, body));
        _localServer = server = new FileServer((_, type, body) => { _localClient.Handle(type, body); return ValueTask.CompletedTask; }, new CurrentUserFileAccess());

        var rights = session.Access?.Permissions ?? SessionPermissions.None;
        Upload.IsEnabled = rights.HasFlag(SessionPermissions.FileWrite);
        Download.IsEnabled = rights.HasFlag(SessionPermissions.FileRead);
        Local.Initialize("Cet ordinateur", () => _localClient, canWrite: true, _ => { });
        Remote.Initialize(computer, () => _session.Files, rights.HasFlag(SessionPermissions.FileWrite), files => _ = SendAsync(files, Remote.CurrentPath));
        Closed += (_, _) =>
        {
            foreach (var t in _transfers.Where(t => t.Running)) t.Cancel.Cancel();
            _localServer.Dispose();
        };
    }

    private void OnUpload(object sender, RoutedEventArgs e) => _ = SendAsync(Local.Selected.Select(f => f.Path), Remote.CurrentPath);
    private void OnDownload(object sender, RoutedEventArgs e) => _ = ReceiveAsync(Remote.Selected, Local.CurrentPath);

    /// <summary>Fichiers déposés sur l'image de l'écran distant : rangés sur son bureau.</summary>
    public async void UploadToDesktop(string[] files)
    {
        if (_session.Files is not { } remote) return;
        try
        {
            var root = await remote.ListAsync("");
            var desktop = root.Entries?.FirstOrDefault()?.Path;
            if (desktop is null) return;
            await Remote.OpenAsync(desktop);
            await SendAsync(files, desktop);
        }
        catch (IOException ex) { Remote.ShowError(ex.Message); }
    }

    private async Task SendAsync(IEnumerable<string> paths, string target)
    {
        if (target.Length == 0) { Remote.ShowError("Ouvrez d'abord le dossier de destination."); return; }
        try
        {
            var files = new List<(string From, string To)>();
            var names = new HashSet<string>(Remote.Names, StringComparer.OrdinalIgnoreCase);
            var chosen = paths.ToList();
            if (!ConfirmOverwrite(chosen.Select(p => Path.GetFileName(p)!).Where(names.Contains).ToList())) return;
            foreach (var path in chosen)
            {
                var to = Path.Combine(target, Path.GetFileName(path.TrimEnd('\\')));
                if (!Directory.Exists(path)) { files.Add((path, to)); continue; }
                await Files.CreateDirectoryAsync(to);
                var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var d in Directory.EnumerateDirectories(path, "*", options)) await Files.CreateDirectoryAsync(Path.Combine(to, Path.GetRelativePath(path, d)));
                files.AddRange(Directory.EnumerateFiles(path, "*", options).Take(MaxFiles).Select(f => (f, Path.Combine(to, Path.GetRelativePath(path, f)))));
            }
            await Task.WhenAll(files.Select(f => TransferAsync($"› {Path.GetFileName(f.From)}", (p, ct) => Files.UploadAsync(f.From, f.To, overwrite: true, p, ct))));
        }
        catch (Exception e) when (FileServer.IsFileError(e)) { Remote.ShowError(e.Message); }
        await Remote.RefreshAsync();
    }

    private async Task ReceiveAsync(IReadOnlyList<FileEntry> entries, string target)
    {
        if (target.Length == 0) { Local.ShowError("Ouvrez d'abord le dossier de destination."); return; }
        try
        {
            var names = new HashSet<string>(Local.Names, StringComparer.OrdinalIgnoreCase);
            if (!ConfirmOverwrite(entries.Select(x => FileClient.SafeLocalName(x.Name)).Where(names.Contains).ToList())) return;
            var files = new List<(FileEntry From, string To)>();
            foreach (var entry in entries) await CollectAsync(entry, target, files, depth: 0);
            await Task.WhenAll(files.Select(f => TransferAsync($"‹ {f.From.Name}", (p, ct) => Files.DownloadAsync(f.From.Path, f.To, overwrite: true, p, ct))));
        }
        catch (Exception e) when (FileServer.IsFileError(e)) { Local.ShowError(e.Message); }
        await Local.RefreshAsync();
    }

    private async Task CollectAsync(FileEntry entry, string target, List<(FileEntry, string)> files, int depth)
    {
        if (depth > 64 || files.Count >= MaxFiles) throw new IOException("Dossier trop profond ou trop de fichiers pour un seul transfert.");
        var to = Path.Combine(target, FileClient.SafeLocalName(entry.Name)); // un nom hostile ne peut pas sortir du dossier choisi
        if (!entry.IsDirectory) { files.Add((entry, to)); return; }
        Directory.CreateDirectory(to);
        foreach (var child in (await Files.ListAsync(entry.Path)).Entries ?? []) await CollectAsync(child, to, files, depth + 1);
    }

    private FileClient Files => _session.Files ?? throw new IOException("La connexion est interrompue.");

    private bool ConfirmOverwrite(List<string> existing) => existing.Count == 0
        || DialogWindow.Confirm(this, "Remplacer", existing.Count == 1 ? $"« {existing[0]} » existe déjà à cet endroit. Le remplacer ?" : $"{existing.Count} éléments existent déjà à cet endroit. Les remplacer ?", "Remplacer");

    private async Task TransferAsync(string name, Func<IProgress<(long, long)>, CancellationToken, Task> run)
    {
        var item = new TransferItem(name);
        _transfers.Insert(0, item);
        TransfersCard.Visibility = Visibility.Visible;
        var last = 0L;
        // Au plus vingt rafraîchissements par seconde, quelle que soit la vitesse du transfert.
        var progress = new ThrottledProgress(p =>
        {
            var now = Environment.TickCount64;
            if (p.Done != p.Total && now - Interlocked.Read(ref last) < 50) return;
            Interlocked.Exchange(ref last, now);
            Dispatcher.BeginInvoke(() => item.Report(p.Done, p.Total));
        });
        try
        {
            await _queue.WaitAsync(item.Cancel.Token);
            try { await run(progress, item.Cancel.Token); }
            finally { _queue.Release(); }
            item.Finish("Terminé, intégrité vérifiée", ok: true);
        }
        catch (OperationCanceledException) { item.Finish("Annulé", ok: false); }
        catch (Exception e) when (FileServer.IsFileError(e)) { item.Finish(e.Message, ok: false); }
    }

    private sealed class ThrottledProgress(Action<(long Done, long Total)> report) : IProgress<(long Done, long Total)>
    {
        public void Report((long Done, long Total) value) => report(value);
    }

    private void OnCancel(object sender, RoutedEventArgs e) => ((TransferItem)((Button)sender).Tag).Cancel.Cancel();

    private void OnClear(object sender, RoutedEventArgs e)
    {
        foreach (var t in _transfers.Where(t => !t.Running).ToList()) _transfers.Remove(t);
        if (_transfers.Count == 0) TransfersCard.Visibility = Visibility.Collapsed;
    }
}
