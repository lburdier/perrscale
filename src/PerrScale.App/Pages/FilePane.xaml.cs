using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PerrScale.App.Windows;
using PerrScale.Core.Files;
using PerrScale.Core.Protocol;

namespace PerrScale.App.Pages;

public partial class FilePane : UserControl
{
    private sealed record Row(FileEntry Entry)
    {
        public string Label => Entry.IsDirectory ? Entry.Name + " ›" : Entry.Name;
        public FontWeight Weight => Entry.IsDirectory ? FontWeights.SemiBold : FontWeights.Normal;
        public string Size => Entry.IsDirectory && Entry.Size == 0 ? "" : Ui.Size(Entry.Size);
        public string Modified => Entry.Modified.Year < 1980 ? "" : Entry.Modified.ToLocalTime().ToString("dd/MM/yy HH:mm");
        public override string ToString() => Entry.Name; // nom lu par les lecteurs d'écran
    }

    private Func<FileClient?> _client = () => null;
    private Action<string[]> _dropped = _ => { };
    private bool _canWrite;
    private string _parent = "";

    public FilePane() => InitializeComponent();

    public string CurrentPath { get; private set; } = "";
    public IReadOnlyList<FileEntry> Selected => List.SelectedItems.OfType<Row>().Select(r => r.Entry).ToList();
    public IEnumerable<string> Names => List.Items.OfType<Row>().Select(r => r.Entry.Name);

    public void Initialize(string title, Func<FileClient?> client, bool canWrite, Action<string[]> dropped)
    {
        Heading.Text = title;
        (_client, _canWrite, _dropped) = (client, canWrite, dropped);
        WriteTools.Visibility = canWrite ? Visibility.Visible : Visibility.Collapsed;
        Loaded += async (_, _) => { if (List.ItemsSource is null) await OpenAsync(""); };
    }

    public void ShowError(string? message)
    {
        Message.Text = message ?? "";
        Message.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    public Task RefreshAsync() => OpenAsync(CurrentPath);

    public Task OpenAsync(string path) => RunAsync(async c =>
    {
        var r = await c.ListAsync(path);
        (CurrentPath, _parent) = (r.Path ?? "", r.Parent ?? "");
        PathBox.Text = CurrentPath;
        Up.IsEnabled = CurrentPath.Length > 0;
        List.ItemsSource = (r.Entries ?? []).Select(e => new Row(e)).ToList();
    });

    private async Task RunAsync(Func<FileClient, Task> work)
    {
        if (_client() is not { } client) { ShowError("La connexion est interrompue."); return; }
        try { ShowError(null); await work(client); }
        catch (Exception e) when (FileServer.IsFileError(e)) { ShowError(e.Message); }
    }

    private async void OnUp(object sender, RoutedEventArgs e) => await OpenAsync(_parent);
    private async void OnRefresh(object sender, RoutedEventArgs e) => await RefreshAsync();
    private async void OnPathKey(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) await OpenAsync(PathBox.Text.Trim()); }
    private async void OnOpen(object sender, RoutedEventArgs e) { if (Selected is [{ IsDirectory: true } d]) await OpenAsync(d.Path); }

    private async void OnListKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnOpen(sender, e);
        else if (e.Key == Key.Back) await OpenAsync(_parent);
        else if (e.Key == Key.Delete && _canWrite) OnDelete(sender, e);
        else if (e.Key == Key.F2 && _canWrite) OnRename(sender, e);
        else if (e.Key == Key.F5) await RefreshAsync();
    }

    private Window Host => Window.GetWindow(this)!;

    private async void OnNewFolder(object sender, RoutedEventArgs e)
    {
        if (CurrentPath.Length == 0) { ShowError("Ouvrez d'abord un dossier."); return; }
        if (DialogWindow.Ask(Host, "Nouveau dossier", "Nom du dossier :", "Créer") is not { } name) return;
        await RunAsync(async c => { await c.CreateDirectoryAsync(Path.Combine(CurrentPath, name)); await RefreshAsync(); });
    }

    private async void OnRename(object sender, RoutedEventArgs e)
    {
        if (CurrentPath.Length == 0 || Selected is not [var entry]) { ShowError("Sélectionnez un seul élément à renommer."); return; }
        if (DialogWindow.Ask(Host, "Renommer", "Nouveau nom :", "Renommer", entry.Name) is not { } name || name == entry.Name) return;
        await RunAsync(async c => { await c.RenameAsync(entry.Path, Path.Combine(CurrentPath, name)); await RefreshAsync(); });
    }

    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        var entries = Selected;
        if (CurrentPath.Length == 0 || entries.Count == 0) { ShowError("Sélectionnez les éléments à supprimer."); return; }
        var what = entries.Count == 1 ? $"« {entries[0].Name} »" : $"{entries.Count} éléments";
        if (!DialogWindow.Confirm(Host, "Supprimer", $"Supprimer définitivement {what} de {Heading.Text} ? Rien n'est placé dans la corbeille.", "Supprimer")) return;
        await RunAsync(async c => { foreach (var x in entries) await c.DeleteAsync(x.Path); await RefreshAsync(); });
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = _canWrite && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_canWrite && e.Data.GetDataPresent(DataFormats.FileDrop)) _dropped((string[])e.Data.GetData(DataFormats.FileDrop));
    }
}
