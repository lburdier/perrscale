using System.ServiceProcess;
using PerrScale.Core;
using PerrScale.Core.Identity;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;
using PerrScale.Core.Signaling;
using PerrScale.Host;

namespace PerrScale.Service;

/// <summary>Emplacements du mode service. Le dossier n'est accessible qu'à SYSTEM et aux administrateurs.</summary>
public static class ServicePaths
{
    public const string ServiceName = "PerrScale";
    public static string InstallDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PerrScale");
    public static string Executable => Path.Combine(InstallDirectory, "PerrScale.exe");
    public static string DataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PerrScale");
    public static string Identity => Path.Combine(DataDirectory, "identity.bin");
    public static string HostConfig => Path.Combine(DataDirectory, "host.bin");
    public static string Settings => Path.Combine(DataDirectory, "service.bin");
    public static string Audit => Path.Combine(DataDirectory, "journal.log");
    /// <summary>Seul fichier lisible par tous : l'identifiant à afficher dans l'interface.</summary>
    public static string PublicInfo => Path.Combine(DataDirectory, "public.json");
}

public sealed record ServiceSettings(string ServerUrl, string? AccessKey)
{
    public static ServiceSettings? Load()
    {
        if (!File.Exists(ServicePaths.Settings)) return null;
        return Json.Read<ServiceSettings>(new DpapiProtector(machineScope: true).Unprotect(File.ReadAllBytes(ServicePaths.Settings)));
    }

    public void Save() => AtomicFile.WriteAllBytes(ServicePaths.Settings, new DpapiProtector(machineScope: true).Protect(Json.Write(this)));
}

public sealed record ServicePublicInfo(string Id, string Version);

/// <summary>Service Windows facultatif : maintient l'accès autorisé quand la session est verrouillée, fermée, ou après un redémarrage.</summary>
public sealed class PerrScaleService : ServiceBase
{
    private HostEngine? _engine;
    private SignalingClient? _signaling;
    private WorkerSupervisor? _supervisor;
    private bool _locked;

    public PerrScaleService()
    {
        ServiceName = ServicePaths.ServiceName;
        CanHandlePowerEvent = true;
        CanHandleSessionChangeEvent = true;
        CanShutdown = true;
    }

    protected override void OnStart(string[] args)
    {
        var settings = ServiceSettings.Load() ?? throw new InvalidOperationException("Service non configuré.");
        var url = ServerEndpoint.Normalize(settings.ServerUrl) ?? throw new InvalidOperationException("Adresse de serveur invalide.");
        var protector = new DpapiProtector(machineScope: true);
        var identity = DeviceIdentity.LoadOrCreate(ServicePaths.Identity, protector);

        _supervisor = new WorkerSupervisor();
        _engine = new HostEngine(identity, new HostConfigStore(ServicePaths.HostConfig, protector), new AuditLog(ServicePaths.Audit),
            new HostEngineOptions { ServiceMode = true, DesktopFactory = _supervisor.CreateSession });
        _supervisor.DisconnectRequested += () => _ = _engine.DisconnectAllAsync("Déconnecté par la personne devant l'ordinateur.");
        _supervisor.SecureAttentionRequested += () => ServiceNative.SendSAS(false);

        _locked = !ServiceNative.UserLoggedOn(ServiceNative.WTSGetActiveConsoleSessionId());
        _signaling = new SignalingClient(identity, new ServerEndpoint(url, settings.AccessKey), acceptsConnections: true);
        _engine.Attach(_signaling);
        _ = _engine.SetStateAsync(CurrentState);
        _signaling.Start();
        _engine.Audit.Write("Service démarré");
    }

    private PresenceState CurrentState => _locked ? PresenceState.Locked : PresenceState.Online;

    protected override bool OnPowerEvent(PowerBroadcastStatus status)
    {
        switch (status)
        {
            // Windows laisse environ deux secondes : suffisant pour prévenir le tableau de bord.
            case PowerBroadcastStatus.Suspend: _engine?.SetStateAsync(PresenceState.Sleeping).Wait(1500); break;
            case PowerBroadcastStatus.ResumeAutomatic or PowerBroadcastStatus.ResumeSuspend:
                _ = _engine?.SetStateAsync(CurrentState);
                _signaling?.Reconnect();
                break;
        }
        return true;
    }

    protected override void OnSessionChange(SessionChangeDescription change)
    {
        switch (change.Reason)
        {
            case SessionChangeReason.SessionLock or SessionChangeReason.SessionLogoff: _locked = true; break;
            case SessionChangeReason.SessionUnlock or SessionChangeReason.SessionLogon: _locked = false; break;
        }
        _ = _engine?.SetStateAsync(CurrentState);
        _supervisor?.SessionChanged();
    }

    protected override void OnStop() => ShutDown();
    protected override void OnShutdown() => ShutDown();

    private void ShutDown()
    {
        Task.Run(async () =>
        {
            if (_engine is not null) { _engine.Audit.Write("Service arrêté"); await _engine.DisposeAsync(); }
            if (_signaling is not null) await _signaling.DisposeAsync();
            if (_supervisor is not null) await _supervisor.DisposeAsync();
        }).Wait(TimeSpan.FromSeconds(8));
    }
}
