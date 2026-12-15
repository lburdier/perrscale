using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PerrScale.Client;
using PerrScale.Core.Rendering;

namespace PerrScale.App.Windows;

/// <summary>Envoie un projet à l'ordinateur contrôlé pour qu'il en fasse le rendu.</summary>
public partial class RenderWindow : Window
{
    private readonly AppCore _core;
    private readonly RemoteSession _session;
    private readonly string _computer;
    private readonly bool _ready;

    public RenderWindow(AppCore core, RemoteSession session, string computer)
    {
        (_core, _session, _computer) = (core, session, computer);
        InitializeComponent();
        App.ThemeTitleBar(this);
        Title = $"Rendu sur {computer}";
        Heading.Text = $"Rendu sur {computer}";
        List.Bind(core.Renders, session.TargetId);
        var direct = string.IsNullOrEmpty(core.Settings.SwissTransferToken) ? 1 : 0;
        Outbound.SelectedIndex = Inbound.SelectedIndex = direct;
        _ready = true;
        OnChoice(this, new RoutedEventArgs());
    }

    private bool UsesLink => Origin.SelectedIndex == 1;
    private static string? Text(TextBox box) => box.Text.Trim().Trim('"') is { Length: > 0 } t ? t : null;
    private static string? Choice(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;
    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void OnChoice(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        var blender = Tool.SelectedIndex == 0;
        SourceRow.Visibility = Show(!UsesLink);
        LinkRow.Visibility = Show(UsesLink);
        SourceNote.Visibility = Show(!UsesLink);
        OutboundForm.Visibility = PortableForm.Visibility = Show(!UsesLink);
        BlenderForm.Visibility = Show(blender);
        CommandForm.Visibility = Show(!blender);
        Scene.IsEnabled = !UsesLink;
        FrameRange.Visibility = Show(AllFrames.IsChecked != true);
        ResultForm.Visibility = Show(Inbound.SelectedIndex == 0);
        var swiss = Inbound.SelectedIndex == 0 || !UsesLink && Outbound.SelectedIndex == 0;
        TransportNote.Text = !swiss ? "Rien ne quitte vos deux ordinateurs. PerrScale doit rester connecté pendant l'envoi du projet et la récupération du résultat."
            : string.IsNullOrEmpty(_core.Settings.SwissTransferToken) ? "Les dépôts automatiques exigent un jeton Infomaniak : ajoutez-le dans les réglages, ou choisissez le transport direct."
            : "Le projet est protégé par un mot de passe aléatoire et vérifié à l'arrivée. SwissTransfer accepte 50 Go et 5 dépôts par heure.";
    }

    private void SetSource(string path)
    {
        Source.Text = path;
        OnSourceChanged(this, new RoutedEventArgs());
    }

    private void OnSourceChanged(object sender, RoutedEventArgs e)
    {
        SendNote.Text = "";
        if (Text(Source) is not { } path) { Scene.ItemsSource = null; return; }
        try
        {
            var scenes = RenderPackage.Scenes(path);
            var selected = Scene.SelectedItem as string;
            Scene.ItemsSource = scenes;
            Scene.SelectedItem = scenes.Contains(selected) ? selected : scenes.FirstOrDefault();
            var exists = Directory.Exists(path) || File.Exists(path);
            SourceNote.Text = !exists ? "Ce dossier ou ce fichier est introuvable."
                : scenes.Length == 0 ? "Aucune scène .blend trouvée ici : choisissez « un autre programme » ou un autre dossier."
                : File.Exists(path) ? "Seul ce fichier sera envoyé. S'il utilise des textures externes, envoyez plutôt son dossier."
                : $"{(scenes.Length == 1 ? "1 scène trouvée" : $"{scenes.Length} scènes trouvées")}. Tout le dossier sera envoyé, sauf les sauvegardes .blend1.";
            if (Directory.Exists(path) && Command.Text.Length == 0 && Directory.EnumerateFiles(path, "*.bat").FirstOrDefault() is { } bat) Command.Text = Path.GetFileName(bat);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or ArgumentException) { SourceNote.Text = x.Message; }
    }

    private void OnPickFolder(object sender, RoutedEventArgs e) { if (PickFolder("Dossier du projet") is { } p) SetSource(p); }
    private void OnPickFile(object sender, RoutedEventArgs e) { if (PickFile("Fichier du projet", "Scène Blender|*.blend|Tous les fichiers|*.*") is { } p) SetSource(p); }
    private void OnPickPortable(object sender, RoutedEventArgs e) { if (PickFolder("Dossier du logiciel portable") is { } p) Portable.Text = p; }
    private void OnPickPortableZip(object sender, RoutedEventArgs e) { if (PickFile("Archive du logiciel portable", "Archive ZIP|*.zip") is { } p) Portable.Text = p; }

    private string? PickFolder(string title) { var d = new OpenFolderDialog { Title = title }; return d.ShowDialog(this) == true ? d.FolderName : null; }
    private string? PickFile(string title, string filter) { var d = new OpenFileDialog { Title = title, Filter = filter }; return d.ShowDialog(this) == true ? d.FileName : null; }

    private void OnDragOver(object sender, DragEventArgs e) { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; }
    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files) return;
        Origin.SelectedIndex = 0;
        SetSource(files[0]);
    }

    private void OnSend(object sender, RoutedEventArgs e)
    {
        if (Build() is not { } settings) return;
        _core.Renders.Start(_session, _computer, settings);
        SendNote.Text = "Envoi commencé : suivez-le ci-dessous.";
    }

    private RenderSettings? Build()
    {
        RenderSettings? Refuse(string why) { SendNote.Text = why; return null; }
        var source = UsesLink ? null : Text(Source);
        var link = UsesLink ? Text(ExistingLink) : null;
        var blender = Tool.SelectedIndex == 0;
        var outbound = UsesLink || Outbound.SelectedIndex == 0 ? RenderTransfer.SwissTransfer : RenderTransfer.Direct;
        var inbound = Inbound.SelectedIndex == 0 ? RenderTransfer.SwissTransfer : RenderTransfer.Direct;

        if (!UsesLink && (source is null || !Directory.Exists(source) && !File.Exists(source))) return Refuse("Choisissez un dossier ou un fichier de projet.");
        if (UsesLink && SwissTransferClient.ParseLink(link) is null) return Refuse("Ce lien n'est pas un lien SwissTransfer (https://www.swisstransfer.com/dl/…).");
        if (blender && !UsesLink && Scene.SelectedItem is null) return Refuse("Ce projet ne contient pas de scène .blend.");
        if (!blender && Text(Command) is null) return Refuse("Indiquez la commande à exécuter.");
        if ((inbound == RenderTransfer.SwissTransfer || !UsesLink && outbound == RenderTransfer.SwissTransfer) && string.IsNullOrEmpty(_core.Settings.SwissTransferToken))
            return Refuse("Ajoutez votre jeton Infomaniak dans les réglages, ou choisissez le transport direct.");
        int first = 0, last = 0;
        var range = blender && AllFrames.IsChecked != true;
        if (range && (!int.TryParse(First.Text, out first) || !int.TryParse(Last.Text, out last) || first > last)) return Refuse("Indiquez une plage d'images valide, par exemple 1 à 250.");
        var portable = UsesLink ? null : Text(Portable);
        if (portable is not null && !Directory.Exists(portable) && !File.Exists(portable)) return Refuse("Le logiciel portable à joindre est introuvable.");

        return new RenderSettings
        {
            Name = source is null ? "projet" : Path.GetFileNameWithoutExtension(source.TrimEnd('\\')),
            Source = source, ExistingLink = link, ExistingLinkPassword = UsesLink ? Text(ExistingPassword) : null,
            ProjectTransfer = outbound, ResultTransfer = inbound,
            Tool = blender ? RenderTool.Blender : RenderTool.Command,
            Scene = blender && !UsesLink ? (string)Scene.SelectedItem! : null,
            FirstFrame = range ? first : null, LastFrame = range ? last : null,
            Format = Choice(Format), CyclesDevice = Choice(Device), BlenderPath = Text(BlenderPath), PortableSoftware = portable, Command = Text(Command),
            AutoStart = AutoStart.IsChecked == true, ResultPassword = inbound == RenderTransfer.SwissTransfer ? Text(ResultPassword) : null, ValidityDays = int.Parse(Choice(Validity)!)
        };
    }
}
