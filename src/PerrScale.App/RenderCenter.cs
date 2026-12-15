using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using PerrScale.App.Windows;
using PerrScale.Client;
using PerrScale.Core.Rendering;

namespace PerrScale.App;

/// <summary>Un rendu affiché : ses boutons dépendent de l'étape et de la présence d'une session ouverte vers son ordinateur.</summary>
public sealed class RenderItem(RenderJob job) : INotifyPropertyChanged
{
    private bool _connected;
    public RenderJob Job { get; private set; } = job;
    public CancellationTokenSource? Sending { get; set; }
    public bool Polling { get; set; }
    /// <summary>Dernier instant où l'état a bougé, mesuré ici : les horloges des deux PC peuvent différer.</summary>
    public DateTime Moved { get; private set; } = DateTime.UtcNow;
    public event PropertyChangedEventHandler? PropertyChanged;

    public void Update(RenderJob job, bool connected)
    {
        if (job == Job && connected == _connected && Moved > DateTime.UtcNow.AddMinutes(-3)) return;
        if (job.Status.Updated != Job.Status.Updated || job.Status.Phase != Job.Status.Phase) Moved = DateTime.UtcNow;
        (Job, _connected) = (job, connected);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    private RenderStatus S => Job.Status;
    private bool Working => S.Phase is RenderPhase.Preparing or RenderPhase.Download or RenderPhase.Organize or RenderPhase.Render or RenderPhase.Deposit;
    private bool Silent => Working && Sending is null && _connected && Moved < DateTime.UtcNow.AddMinutes(-3);

    public string Name => Job.Name;
    public string Where => $"{Job.ComputerName} · {Ui.Ago(Job.Created)}";
    public string Phase => Silent ? "sans nouvelles" : S.Phase switch
    {
        RenderPhase.Preparing => "envoi du projet",
        RenderPhase.Download => "téléchargement",
        RenderPhase.Organize => "rangement",
        RenderPhase.Ready => "prêt à lancer",
        RenderPhase.Render => "rendu en cours",
        RenderPhase.Deposit => "dépôt du résultat",
        RenderPhase.AwaitingToken => "dépôt en attente",
        RenderPhase.Done => "terminé",
        RenderPhase.Failed => "échec",
        _ => "annulé"
    };
    public Brush PhaseBrush => App.Brush(Silent ? "Warn" : S.Phase switch { RenderPhase.Done => "Good", RenderPhase.Failed => "Bad", RenderPhase.Canceled => "Off", RenderPhase.Ready or RenderPhase.AwaitingToken => "Warn", _ => "Info" });

    public string Detail
    {
        get
        {
            if (Silent) return "La fenêtre de rendu du PC distant a peut-être été fermée. Vous pouvez reprendre le rendu.";
            var text = S.Message ?? "";
            if (S.Phase == RenderPhase.Render) text += S.Total > 0 ? $" : {S.Done} sur {S.Total} images" : S.Done > 0 ? $" : {S.Done} {(S.Done == 1 ? "fichier" : "fichiers")}" : "";
            else if (Working && S.Total > 4096) text += $" : {Ui.Size(S.Done)} sur {Ui.Size(S.Total)}";
            if (!_connected && !S.Finished) text += "\nOuvrez une session vers cet ordinateur pour actualiser son état. Le rendu, lui, continue.";
            return text;
        }
    }

    public double Percent => S.Total > 0 ? Math.Min(100, 100.0 * S.Done / S.Total) : 0;
    public Visibility BarVisibility => Show(Working && S.Total > 0);

    public string LinkText => S.Link ?? (S.Finished ? "pas de lien" : "lien en attente");
    public Visibility LinkVisibility => Show(Job.ResultTransfer == RenderTransfer.SwissTransfer && S.Phase is not (RenderPhase.Failed or RenderPhase.Canceled) || S.Link is not null);
    public bool CanCopyLink => S.Link is not null;
    public string CopyTip => S.Link is null ? "Le lien sera copiable dès que le dépôt du résultat sera terminé." : "Copier le lien SwissTransfer";

    public Visibility LaunchVisibility => Show(_connected && S.Phase == RenderPhase.Ready);
    public Visibility RetryVisibility => Show(_connected && Job.Folder is not null && (Silent || S.Phase is RenderPhase.Failed or RenderPhase.Canceled));
    public Visibility DepositVisibility => Show(_connected && Job.Folder is not null && (S.Phase == RenderPhase.AwaitingToken || S.Phase == RenderPhase.Failed && S.Result is not null));
    public Visibility FetchVisibility => Show(_connected && S.Result is not null && S.Phase is not RenderPhase.Deposit);
    public Visibility CancelVisibility => Show(Sending is not null || _connected && !S.Finished && !Silent);
    public Visibility RemoveVisibility => Show(Sending is null && (S.Finished || !_connected || Silent));
    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>Suit tous les rendus, quel que soit l'ordinateur. Vit tant que l'application est ouverte ; la liste survit à sa fermeture.</summary>
public sealed class RenderCenter
{
    private readonly AppCore _core;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(30) };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };

    public RenderCenter(AppCore core)
    {
        _core = core;
        foreach (var job in core.Settings.Renders.OrderByDescending(j => j.Created))
        {
            // L'envoi vivait dans l'application : s'il n'était pas fini à sa fermeture, il est perdu.
            var lost = job.Folder is null && !job.Status.Finished;
            Items.Add(new RenderItem(lost ? job with { Status = new(RenderPhase.Failed, "PerrScale a été fermé pendant l'envoi du projet.") } : job));
        }
        _timer.Tick += (_, _) => Poll();
        _timer.Start();
    }

    public ObservableCollection<RenderItem> Items { get; } = [];
    public HttpClient Http => _http;

    private RenderRunner? RunnerFor(string computer) =>
        Application.Current.Windows.OfType<ViewerWindow>().FirstOrDefault(v => v.TargetId == computer)?.Session is { State: SessionState.Connected, Files: not null } session ? new RenderRunner(session, _http, _core.Settings.SwissTransferToken) : null;

    private void Save() => _core.UpdateSettings(s => s with { Renders = [.. Items.Select(i => i.Job)] });

    private void Apply(RenderItem item, RenderJob job)
    {
        var keep = item.Job.Status.Phase != job.Status.Phase || item.Job.Folder != job.Folder || item.Job.Status.Link != job.Status.Link;
        item.Update(job, RunnerFor(job.ComputerId) is not null);
        if (keep) Save(); // inutile d'écrire sur le disque à chaque pour cent
    }

    public async void Start(RemoteSession session, string computerName, RenderSettings settings)
    {
        var item = new RenderItem(new RenderJob(Guid.NewGuid(), session.TargetId, computerName, settings.Name, DateTimeOffset.Now) { ResultTransfer = settings.ResultTransfer, ResultPassword = settings.ResultPassword });
        using var cancel = new CancellationTokenSource();
        item.Sending = cancel;
        Items.Insert(0, item);
        Save();
        var ui = Application.Current.Dispatcher;
        try
        {
            var runner = new RenderRunner(session, _http, _core.Settings.SwissTransferToken);
            var folder = await Task.Run(() => runner.StartAsync(settings, s => ui.BeginInvoke(() => { if (item.Sending is not null) Apply(item, item.Job with { Status = s }); }), cancel.Token));
            item.Sending = null;
            Apply(item, item.Job with { Folder = folder, Status = new(RenderPhase.Organize, "Script lancé sur le PC distant") });
        }
        catch (OperationCanceledException) { item.Sending = null; Apply(item, item.Job with { Status = new(RenderPhase.Canceled, "Envoi annulé") }); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException) { item.Sending = null; Apply(item, item.Job with { Status = new(RenderPhase.Failed, e.Message) }); }
    }

    private async void Poll()
    {
        foreach (var item in Items.ToArray())
        {
            var runner = RunnerFor(item.Job.ComputerId);
            item.Update(item.Job, runner is not null);
            if (runner is null || item.Polling || item.Job.Folder is not { } folder || item.Job.Status.Finished) continue;
            item.Polling = true;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                if (await runner.ReadStatusAsync(folder, timeout.Token) is { } status && !item.Job.Status.Finished) Apply(item, item.Job with { Status = status });
            }
            catch (Exception e) when (e is IOException or OperationCanceledException) { /* prochain passage */ }
            finally { item.Polling = false; }
        }
    }

    /// <returns>Null si l'action a réussi, sinon le message d'erreur.</returns>
    private async Task<string?> TryAsync(RenderItem item, Func<RenderRunner, string, Task> action)
    {
        if (RunnerFor(item.Job.ComputerId) is not { } runner) return $"Ouvrez d'abord une session vers {item.Job.ComputerName}.";
        try { await action(runner, item.Job.Folder!); return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return e.Message; }
    }

    public Task<string?> LaunchAsync(RenderItem item) => TryAsync(item, (r, f) => r.StartRenderAsync(f));

    public Task<string?> RestartAsync(RenderItem item, RenderStep step) => TryAsync(item, async (r, f) =>
    {
        await r.LaunchAsync(f, step);
        Apply(item, item.Job with { Status = new(step == RenderStep.Deposit ? RenderPhase.Deposit : RenderPhase.Organize, "Script relancé sur le PC distant") });
    });

    public Task<string?> CancelAsync(RenderItem item)
    {
        if (item.Sending is { } sending) { sending.Cancel(); return Task.FromResult<string?>(null); }
        return TryAsync(item, (r, f) => r.CancelAsync(f));
    }

    public Task<string?> FetchAsync(RenderItem item, string path, IProgress<(long, long)> progress) => TryAsync(item, (r, _) => r.FetchResultAsync(item.Job.Status, path, progress));

    /// <summary>Retire le rendu de la liste ; les fichiers restent sur le PC distant.</summary>
    public void Remove(RenderItem item) { Items.Remove(item); Save(); }
}
