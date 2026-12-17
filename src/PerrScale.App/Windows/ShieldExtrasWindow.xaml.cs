using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PerrScale.App.Windows;

/// <summary>Choix de ce que l'écran de verrouillage PerrScale montre en plus de l'heure : applications ouvertes, tâches, projets.</summary>
public partial class ShieldExtrasWindow : Window
{
    private static readonly int[] Durations = [5, 8, 15, 30, 60];
    private readonly AppCore _core;
    private readonly ObservableCollection<ProjectDraft> _projects;
    private bool _saved;

    public ShieldExtrasWindow(AppCore core)
    {
        _core = core;
        InitializeComponent();
        App.ThemeTitleBar(this);
        var extras = core.Settings.ShieldExtras;
        ShowApps.IsChecked = extras.ShowApps;
        ShowTasks.IsChecked = extras.ShowTasks;
        Tasks.Text = string.Join(Environment.NewLine, extras.Tasks);
        ShowProjects.IsChecked = extras.ShowProjects;
        _projects = [.. extras.Projects.Select(p => new ProjectDraft { Title = p.Title, Text = p.Text, Image = p.Image })];
        Projects.ItemsSource = _projects;
        foreach (var seconds in Durations) Interval.Items.Add(new ComboBoxItem { Content = $"{seconds} secondes chacun", Tag = seconds });
        Interval.SelectedIndex = Math.Max(0, Array.IndexOf(Durations, Durations.OrderBy(d => Math.Abs(d - extras.ProjectSeconds)).First()));
        Refresh();
        _projects.CollectionChanged += (_, _) => Refresh();
        Closed += (_, _) => { if (!_saved) Prune(); };
    }

    private void Refresh() => AddProject.IsEnabled = _projects.Count < ShieldExtras.MaxProjects;

    /// <summary>Images choisies puis abandonnées, ou de projets retirés : seules restent celles des réglages enregistrés.</summary>
    private void Prune() => ShieldLook.PruneProjects(_core.Paths, _core.Settings.ShieldExtras.Projects.Select(p => p.Image));

    private void OnAddProject(object sender, RoutedEventArgs e)
    {
        _projects.Add(new ProjectDraft());
        ShowProjects.IsChecked = true;
    }

    private static ProjectDraft Draft(object sender) => (ProjectDraft)((Button)sender).Tag;

    private void OnRemoveProject(object sender, RoutedEventArgs e) => _projects.Remove(Draft(sender));
    private void OnClearImage(object sender, RoutedEventArgs e) => Draft(sender).Image = null;

    private void OnProjectImage(object sender, RoutedEventArgs e)
    {
        var draft = Draft(sender);
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Image du projet", Filter = "Images|*.jpg;*.jpeg;*.png;*.bmp;*.webp;*.heic;*.tif;*.tiff|Tous les fichiers|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        var error = ShieldLook.ImportProject(_core.Paths, dialog.FileName, out var copy);
        Problem.Text = error ?? "";
        if (copy is not null) draft.Image = copy;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var extras = new ShieldExtras
        {
            ShowApps = ShowApps.IsChecked == true,
            ShowTasks = ShowTasks.IsChecked == true,
            Tasks = Tasks.Text.Split('\n'),
            ShowProjects = ShowProjects.IsChecked == true,
            Projects = [.. _projects.Select(p => new ShieldProject(p.Title, p.Text, p.Image))],
            ProjectSeconds = Interval.SelectedItem is ComboBoxItem { Tag: int seconds } ? seconds : 8
        }.Clean();
        _core.UpdateSettings(s => s with { ShieldExtras = extras });
        _saved = true;
        Prune();
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    /// <summary>Projet en cours de modification.</summary>
    public sealed class ProjectDraft : INotifyPropertyChanged
    {
        private string? _image;
        public string Title { get; set; } = "";
        public string? Text { get; set; }
        public string? Image
        {
            get => _image;
            set
            {
                _image = value;
                Preview = ShieldLook.Load(value, 256);
                PropertyChanged?.Invoke(this, new(nameof(Preview)));
                PropertyChanged?.Invoke(this, new(nameof(ClearVisibility)));
            }
        }
        public ImageSource? Preview { get; private set; }
        public Visibility ClearVisibility => _image is null ? Visibility.Collapsed : Visibility.Visible;
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
