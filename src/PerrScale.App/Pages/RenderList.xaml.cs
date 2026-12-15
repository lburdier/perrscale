using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using PerrScale.App.Windows;
using PerrScale.Core.Rendering;

namespace PerrScale.App.Pages;

/// <summary>Liste des rendus, commune à la page « rendus » et à la fenêtre d'un ordinateur.</summary>
public partial class RenderList : UserControl
{
    private RenderCenter _center = null!;

    public RenderList() => InitializeComponent();

    public void Bind(RenderCenter center, string? computer = null)
    {
        _center = center;
        // Une vue propre à ce contrôle : le filtre d'une fenêtre ne doit pas s'appliquer à la page principale.
        var view = new ListCollectionView(center.Items);
        if (computer is not null) view.Filter = i => ((RenderItem)i).Job.ComputerId == computer;
        Items.ItemsSource = view;
    }

    private static RenderItem Item(object sender) => (RenderItem)((FrameworkElement)sender).DataContext;

    private void Say(string? text)
    {
        Notice.Text = text ?? "";
        Notice.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnLaunch(object sender, RoutedEventArgs e) => Say(await _center.LaunchAsync(Item(sender)) ?? "Ordre envoyé : le rendu démarre dans quelques secondes.");
    private async void OnRetry(object sender, RoutedEventArgs e)
    {
        var item = Item(sender);
        // Sans scène rangée sur place, il faut repartir de la récupération ; sinon seul le rendu est à refaire.
        Say(await _center.RestartAsync(item, item.Job.Status.Phase == RenderPhase.Failed && item.Job.Status.Message?.Contains("rendu", StringComparison.OrdinalIgnoreCase) != true ? RenderStep.Fetch : RenderStep.Render));
    }
    private async void OnDeposit(object sender, RoutedEventArgs e) => Say(await _center.RestartAsync(Item(sender), RenderStep.Deposit));
    private async void OnCancel(object sender, RoutedEventArgs e) => Say(await _center.CancelAsync(Item(sender)));

    private async void OnFetch(object sender, RoutedEventArgs e)
    {
        var item = Item(sender);
        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = Path.GetFileName(item.Job.Status.Result!), Filter = "Archive ZIP|*.zip", Title = "Enregistrer le résultat" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var progress = new Progress<(long Done, long Total)>(p => Say($"Récupération de {dialog.SafeFileName} : {Ui.Size(p.Done)} sur {Ui.Size(p.Total)}"));
        var error = await _center.FetchAsync(item, dialog.FileName, progress);
        await Dispatcher.InvokeAsync(() => Say(error ?? $"Résultat enregistré : {dialog.FileName}"), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        var item = Item(sender);
        Ui.Copy(item.Job.Status.Link!);
        Say(item.Job.ResultPassword is { Length: > 0 } p ? $"Lien copié. Mot de passe à transmettre séparément : {p}" : "Lien copié. Toute personne qui le reçoit peut télécharger le résultat.");
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        var item = Item(sender);
        if (DialogWindow.Confirm(Window.GetWindow(this)!, "Retirer le rendu", $"Retirer « {item.Name} » de la liste ? Ses fichiers restent sur {item.Job.ComputerName}, dans le dossier « {RenderScripts.RootFolder} » de l'utilisateur.", "Retirer")) _center.Remove(item);
    }
}
