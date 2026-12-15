using System.Windows.Controls;
using PerrScale.Core.Identity;
using PerrScale.Core.Security;

namespace PerrScale.App.Pages;

public partial class JournalPage : UserControl, IDisposable
{
    private readonly AuditLog _log;

    public JournalPage(AppCore core) : this(core.Audit, core.Service is not null) { }

    /// <param name="embedded">Sans titre ni marges, pour figurer dans une autre fenêtre.</param>
    public JournalPage(AuditLog log, bool serviceInstalled, bool embedded = false)
    {
        _log = log;
        InitializeComponent();
        if (embedded) { Heading.Visibility = System.Windows.Visibility.Collapsed; Root.Margin = new System.Windows.Thickness(0); }
        _log.Written += OnWritten;
        _note = serviceInstalled ? " Les connexions reçues par le service figurent dans son propre journal, visible dans la configuration du service." : "";
        Refresh();
    }

    private readonly string _note;
    private void OnWritten(AuditEntry _) => Dispatcher.BeginInvoke(Refresh);

    private void Refresh()
    {
        var entries = _log.ReadAll();
        Entries.ItemsSource = entries.Reverse().Take(2000).Select(e => new
        {
            Time = e.Time.LocalDateTime.ToString("dd/MM/yyyy HH:mm:ss"), e.Event,
            Peer = e.PeerName ?? DeviceId.Format(e.PeerId), Detail = string.Join(" · ", new[] { DeviceId.Format(e.PeerId), e.Detail }.Where(x => !string.IsNullOrEmpty(x)))
        }).ToList();
        var intact = _log.VerifyChain();
        Chain.Text = (entries.Count == 0 ? "Aucun événement pour l'instant. Les connexions, refus et transferts de fichiers seront inscrits ici."
            : intact ? $"{entries.Count} événements. Aucune ligne modifiée ou retirée au milieu du journal."
            : "Attention : ce journal a été modifié en dehors de PerrScale.") + _note;
        Chain.SetResourceReference(TextBlock.ForegroundProperty, intact ? "Muted" : "Bad");
    }

    public void Dispose() => _log.Written -= OnWritten;
}
