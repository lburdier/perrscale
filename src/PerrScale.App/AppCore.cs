using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using Microsoft.Win32;
using PerrScale.App.Windows;
using PerrScale.Core;
using PerrScale.Core.Identity;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;
using PerrScale.Core.Signaling;
using PerrScale.Host;
using PerrScale.Service;

namespace PerrScale.App;

public sealed record AppPaths(string Directory)
{
    public string Identity => Path.Combine(Directory, "identity.bin");
    public string Settings => Path.Combine(Directory, "settings.bin");
    public string HostConfig => Path.Combine(Directory, "host.bin");
    public string Audit => Path.Combine(Directory, "journal.log");

    /// <summary>
    /// Données dans le profil Windows, ou à côté de l'exécutable si un dossier « PerrScaleData » y existe (clé USB).
    /// Dans ce cas, un sous-dossier par machine et par compte : chaque ordinateur garde sa propre identité.
    /// </summary>
    public static AppPaths Resolve(string? forced)
    {
        if (forced is not null) return new(Path.GetFullPath(forced));
        var beside = Path.Combine(ExecutableDirectory, "PerrScaleData");
        return new(System.IO.Directory.Exists(beside)
            ? Path.Combine(beside, $"{Environment.MachineName}-{Environment.UserName}")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PerrScale"));
    }

    public static string ExecutableDirectory => Path.GetDirectoryName(Environment.ProcessPath)!;
}

public sealed record SavedComputer(string Id, string Name)
{
    public byte[]? PublicKey { get; init; }
    public string[] MacAddresses { get; init; } = [];
    public string? OperatingSystem { get; init; }
    public bool ServiceMode { get; init; }
    /// <summary>Nom choisi par l'utilisateur : la prochaine connexion ne l'écrase pas.</summary>
    public bool Renamed { get; init; }
    /// <summary>Mot de passe ou code PIN Windows de cet ordinateur, mémorisé seulement si l'utilisateur l'a demandé. Chiffré avec le reste des réglages.</summary>
    public string? UnlockSecret { get; init; }
    public DateTimeOffset? LastConnected { get; init; }
}

public sealed record AppSettings
{
    public string ServerUrl { get; init; } = "";
    public string? AccessKey { get; init; }
    public string DeviceName { get; init; } = Environment.MachineName;
    public ThemeChoice Theme { get; init; }
    public bool AcceptConnections { get; init; } = true;
    public bool DirectConnections { get; init; } = true;
    public bool CloseToTray { get; init; } = true;
    public SavedComputer[] Computers { get; init; } = [];

    /// <summary>Jeton d'API Infomaniak, chiffré avec le reste des réglages. Sert aux dépôts SwissTransfer du mode rendu.</summary>
    public string? SwissTransferToken { get; init; }
    public bool CheckUpdates { get; init; } = true;
    public bool InstallUpdates { get; init; }
    /// <summary>Demande à chaque ouverture l'accord de Windows pour l'aide de déverrouillage.</summary>
    public bool UnlockWithoutService { get; init; }
    /// <summary>L'écran de verrouillage PerrScale prend l'apparence d'une mise à jour de Windows, sauf si le contrôleur en demande une autre.</summary>
    public bool ShieldAsUpdate { get; init; }
    /// <summary>Applications ouvertes, tâches et projets montrés sur l'écran de verrouillage.</summary>
    public ShieldExtras ShieldExtras { get; init; } = new();
    public Core.Rendering.RenderJob[] Renders { get; init; } = [];

    public static AppSettings Load(string path)
    {
        try { if (File.Exists(path)) return Json.Read<AppSettings>(new DpapiProtector(false).Unprotect(File.ReadAllBytes(path))); }
        catch (Exception e) when (e is CryptographicException or InvalidDataException or IOException) { /* autre compte ou fichier abîmé : réglages par défaut */ }
        // « perrscale.json » à côté de l'exécutable : serveur préconfiguré pour un déploiement sur plusieurs PC.
        try
        {
            var preset = Path.Combine(AppPaths.ExecutableDirectory, "perrscale.json");
            if (File.Exists(preset)) return Json.Read<AppSettings>(File.ReadAllBytes(preset));
        }
        catch (Exception e) when (e is InvalidDataException or IOException) { }
        return new AppSettings();
    }

    public void Save(string path) => AtomicFile.WriteAllBytes(path, new DpapiProtector(false).Protect(Json.Write(this)));
}

/// <summary>Assemble identité, serveur, moteur hôte et fenêtres. Toutes les notifications arrivent sur le fil de l'interface.</summary>
public sealed class AppCore : IHostApproval, IAsyncDisposable
{
    private readonly BannerIndicator _banner = new(Application.Current.Dispatcher);
    private readonly Dictionary<string, PresenceState> _presence = [];
    private readonly Dictionary<string, PresenceGuard> _guards = [];
    private SignalingClient? _signaling;

    public AppCore(AppPaths paths)
    {
        Paths = paths;
        Settings = AppSettings.Load(paths.Settings);
        Identity = LoadIdentity(paths);
        Audit = new AuditLog(paths.Audit);
        HostConfig = new HostConfigStore(paths.HostConfig, new DpapiProtector(false));
        Host = new HostEngine(Identity, HostConfig, Audit, new HostEngineOptions { Approval = this, DesktopFactory = c => Unlock!.Link.CreateSession(c, new Desktop.DesktopSessionOptions { Shield = r => Shield!.Set(r.On, c.PeerName, r.Style), WatchInput = on => Shield!.Watch(on, c.PeerName), WatchingInput = () => Shield!.Watching }) });
        Host.SessionsChanged += () => OnUi(() => { _banner.Show([.. Host.Sessions.Select(s => s.PeerName)]); Changed?.Invoke(); });
        Host.AccessCodeChanged += () => OnUi(() => Changed?.Invoke());
        HostConfig.Changed += _ => OnUi(() => Changed?.Invoke());
        Renders = new RenderCenter(this);
        Health = new HealthCenter(paths);
        Updates = new UpdateCenter(this);
        Unlock = new UnlockCenter(this);
        Shield = new ShieldCenter(this);
        Autostart = new Autostart(paths == AppPaths.Resolve(null) ? null : paths.Directory);
        _banner.DisconnectRequested += () => _ = Host.DisconnectAllAsync("Déconnecté par la personne devant l'ordinateur.");
    }

    private static DeviceIdentity LoadIdentity(AppPaths paths)
    {
        try { return DeviceIdentity.LoadOrCreate(paths.Identity, new DpapiProtector(false)); }
        catch (CryptographicException)
        {
            // Dossier copié depuis un autre PC ou compte : la clé y est indéchiffrable. On la met de côté et on en crée une neuve.
            File.Move(paths.Identity, paths.Identity + ".ancien", overwrite: true);
            return DeviceIdentity.LoadOrCreate(paths.Identity, new DpapiProtector(false));
        }
    }

    public AppPaths Paths { get; }
    public AppSettings Settings { get; private set; }
    public DeviceIdentity Identity { get; }
    public HostConfigStore HostConfig { get; }
    public HostEngine Host { get; }
    public AuditLog Audit { get; }
    public SignalingClient? Signaling => _signaling;
    public RenderCenter Renders { get; }
    public HealthCenter Health { get; }
    public UpdateCenter Updates { get; }
    public UnlockCenter Unlock { get; }
    public ShieldCenter Shield { get; }
    public Autostart Autostart { get; }

    /// <summary>
    /// Non null quand le service est installé : c'est alors lui qui reçoit les connexions permanentes. Cette fenêtre ne garde
    /// que les codes, avec les droits de l'utilisateur : un code n'ouvre donc jamais un accès de niveau système.
    /// </summary>
    public ServicePublicInfo? Service { get; private set; }
    public bool HostsConnections => Settings.AcceptConnections;
    public string DisplayedId => Service?.Id ?? Identity.Id;

    public event Action? Changed;

    internal void Notify() => Changed?.Invoke();
    internal void OnUi(Action action) => Application.Current?.Dispatcher.BeginInvoke(action);

    public void Start()
    {
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerMode;
        RestartSignaling();
        Autostart.Repair();
        if (Settings.UnlockWithoutService && CanOfferUnlock) Unlock.Enable();
    }

    /// <summary>Inutile avec le service, qui voit déjà l'écran de connexion, ou si cet ordinateur n'accepte personne.</summary>
    public bool CanOfferUnlock => Service is null && HostsConnections;

    public void SetUnlockWithoutService(bool wanted)
    {
        UpdateSettings(s => s with { UnlockWithoutService = wanted });
        if (wanted && CanOfferUnlock) Unlock.Enable(); else Unlock.Disable();
    }

    public void UpdateSettings(Func<AppSettings, AppSettings> change)
    {
        var before = Settings;
        Settings = change(before);
        Settings.Save(Paths.Settings);
        if (before.Theme != Settings.Theme) App.ApplyTheme(Settings.Theme);
        if (before.ServerUrl != Settings.ServerUrl || before.AccessKey != Settings.AccessKey || before.AcceptConnections != Settings.AcceptConnections) RestartSignaling();
        else if (_signaling is { } s)
        {
            s.DirectConnectionsEnabled = Settings.DirectConnections;
            _ = s.WatchAsync(Settings.Computers.Select(c => c.Id));
        }
        Changed?.Invoke();
    }

    /// <summary>À appeler aussi après l'installation ou le retrait du service.</summary>
    public void RestartSignaling()
    {
        if (_signaling is { } old)
        {
            Host.Detach(old);
            _ = old.DisposeAsync().AsTask();
            _signaling = null;
            _presence.Clear();
        }
        Service = ServiceInstaller.PublicInfo;
        Host.AttendedOnly = Service is not null;
        if (HostsConnections) { if (Host.AccessCode is null) Host.RegenerateAccessCode(); }
        else Host.DisableAccessCode();
        if (!CanOfferUnlock) Unlock.Disable();

        if (ServerEndpoint.Normalize(Settings.ServerUrl) is { } url)
        {
            var s = new SignalingClient(Identity, new ServerEndpoint(url, Settings.AccessKey), HostsConnections) { DirectConnectionsEnabled = Settings.DirectConnections };
            s.ConnectionChanged += () => OnUi(() =>
            {
                if (s != _signaling) return;
                if (!s.IsConnected) _presence.Clear();
                else foreach (var v in Application.Current.Windows.OfType<ViewerWindow>()) v.RetryNow();
                Changed?.Invoke();
            });
            s.PresenceChanged += (id, state) => OnUi(() => { _presence[id] = state; Changed?.Invoke(); });
            s.GuardChanged += (id, guard) => OnUi(() => { if (_guards.GetValueOrDefault(id) == guard) return; _guards[id] = guard; Changed?.Invoke(); });
            if (HostsConnections) Host.Attach(s);
            _ = s.WatchAsync(Settings.Computers.Select(c => c.Id));
            _signaling = s;
            s.Start();
        }
        Changed?.Invoke();
    }

    /// <summary>Ouvre la configuration du service dans un second processus ; Windows affiche sa demande d'autorisation (UAC).</summary>
    public async void OpenServiceSetup()
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
        start.ArgumentList.Add("--service-setup");
        start.ArgumentList.Add("--data");
        start.ArgumentList.Add(Paths.Directory);
        try
        {
            using var process = Process.Start(start);
            if (process is not null) await process.WaitForExitAsync();
        }
        catch (Win32Exception) { return; } // demande refusée
        if (Application.Current is not null) RestartSignaling();
    }

    // ---------------------------------------------------------------- ordinateurs

    /// <summary>Garde ou écran de verrouillage PerrScale d'un de vos ordinateurs, tel qu'il l'annonce par le serveur.</summary>
    public PresenceGuard GuardOf(string id) => _guards.GetValueOrDefault(id);
    public PresenceState? PresenceOf(string id) => _presence.TryGetValue(id, out var s) ? s : null;

    public void Remember(SavedComputer computer) => UpdateSettings(s => s with { Computers = [.. s.Computers.Where(c => c.Id != computer.Id), computer] });
    public void Forget(string id) { Health.Forget(id); UpdateSettings(s => s with { Computers = [.. s.Computers.Where(c => c.Id != id)] }); }

    /// <param name="code">Code de connexion déjà saisi, présenté à la place du mot de passe.</param>
    /// <param name="unlock">Propose le déverrouillage dès que l'écran de connexion Windows apparaît.</param>
    public void OpenViewer(string id, string? code = null, bool unlock = false)
    {
        // Une fenêtre par ordinateur, autant d'ordinateurs que l'on veut.
        if (Application.Current.Windows.OfType<ViewerWindow>().FirstOrDefault(v => v.TargetId == id) is { } open)
        {
            if (!open.Ended) { Ui.BringToFront(open); if (unlock) open.Unlock(); return; }
            open.Close();
        }
        new ViewerWindow(this, id, code, unlock).Show();
    }

    /// <summary>Réveille une machine : directement si elle est sur ce réseau, et via les autres machines allumées qui nous font confiance.</summary>
    public async Task<int> WakeAsync(SavedComputer target)
    {
        await WakeOnLan.SendAsync(target.MacAddresses);
        var relays = Settings.Computers.Where(c => c.Id != target.Id && PresenceOf(c.Id) is PresenceState.Online or PresenceState.Locked && c.Id != target.Id).ToList();
        var asked = 0;
        foreach (var r in relays) if (_signaling is { } s && await s.RequestWakeAsync(r.Id, target.MacAddresses)) asked++;
        return asked;
    }

    // ---------------------------------------------------------------- hôte

    public Task<bool> AskAsync(ApprovalKind kind, string peerId, string peerName, CancellationToken ct) =>
        Application.Current.Dispatcher.Invoke(() => ApprovalWindow.AskAsync(kind, peerId, peerName, ct));

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock) _ = Host.SetStateAsync(PresenceState.Locked);
        if (e.Reason is SessionSwitchReason.SessionUnlock) { _ = Host.SetStateAsync(PresenceState.Online); Shield.OnWindowsUnlocked(); }
    }

    private void OnPowerMode(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) Host.SetStateAsync(PresenceState.Sleeping).Wait(1000);
        if (e.Mode == PowerModes.Resume) { _ = Host.SetStateAsync(PresenceState.Online); _signaling?.Reconnect(); }
    }

    public async ValueTask DisposeAsync()
    {
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerMode;
        await Host.DisposeAsync();
        await Unlock.DisposeAsync();
        if (_signaling is not null) await _signaling.DisposeAsync();
        HostConfig.Dispose();
    }
}
