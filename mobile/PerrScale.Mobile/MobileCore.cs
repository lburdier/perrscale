using System.Security.Cryptography;
using System.Text.Json;
using PerrScale.Client;
using PerrScale.Core;
using PerrScale.Core.Identity;
using PerrScale.Core.Security;
using PerrScale.Core.Signaling;

namespace PerrScale.Mobile;

/// <summary>Un ordinateur enregistré sur ce téléphone, comme dans la liste de la version PC.</summary>
public sealed record MobileComputer(string Id, string Name)
{
    public byte[]? PublicKey { get; init; }
    public string[] MacAddresses { get; init; } = [];
}

public sealed record MobileSettings
{
    public string? ServerUrl { get; init; }
    public string DeviceName { get; init; } = DefaultName();
    public MobileComputer[] Computers { get; init; } = [];

    private static string DefaultName()
    {
        // Le nom donné au téléphone dans Android (« Galaxy de Lucas ») parle plus que son code modèle (« SM-S911B »).
        var name = DeviceInfo.Current.Name;
        if (!string.IsNullOrWhiteSpace(name)) return name.Trim();
        var model = DeviceInfo.Current.Model;
        return string.IsNullOrWhiteSpace(model) ? "Téléphone" : $"Téléphone {model}".Trim();
    }
}

/// <summary>
/// Clé d'identité chiffrée par une clé gardée dans le coffre d'Android (SecureStorage, adossé au Keystore) :
/// copier les fichiers de l'application sur un autre téléphone ne copie pas l'identité.
/// </summary>
public sealed class KeystoreProtector(byte[] key) : ISecretProtector
{
    private const string Name = "cle-locale";

    public static async Task<KeystoreProtector> CreateAsync()
    {
        var stored = await SecureStorage.Default.GetAsync(Name);
        if (stored is not null) return new(Convert.FromBase64String(stored));
        var key = RandomNumberGenerator.GetBytes(32);
        await SecureStorage.Default.SetAsync(Name, Convert.ToBase64String(key));
        return new(key);
    }

    public byte[] Protect(byte[] clear)
    {
        var sealedData = new byte[12 + 16 + clear.Length];
        RandomNumberGenerator.Fill(sealedData.AsSpan(0, 12));
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(sealedData.AsSpan(0, 12), clear, sealedData.AsSpan(28), sealedData.AsSpan(12, 16));
        return sealedData;
    }

    public byte[] Unprotect(byte[] sealedData)
    {
        if (sealedData.Length < 28) throw new CryptographicException("Données protégées tronquées.");
        var clear = new byte[sealedData.Length - 28];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(sealedData.AsSpan(0, 12), sealedData.AsSpan(28), sealedData.AsSpan(12, 16), clear);
        return clear;
    }
}

/// <summary>État de l'application : identité, serveur, ordinateurs enregistrés et leur présence.</summary>
public sealed class MobileCore
{
    private const string AccessKeyName = "cle-acces-serveur";
    private static readonly string Folder = FileSystem.AppDataDirectory;
    private static string SettingsPath => Path.Combine(Folder, "reglages.json");
    private readonly Dictionary<string, PresenceState> _presence = [];
    private readonly Dictionary<string, PresenceGuard> _guards = [];
    private string? _accessKey;

    public static MobileCore? Current { get; private set; }
    public MobileSettings Settings { get; private set; }
    public DeviceIdentity Identity { get; }
    public SignalingClient? Signaling { get; private set; }
    public bool ServerConnected => Signaling?.IsConnected == true;
    public bool Configured => ServerEndpoint.Normalize(Settings.ServerUrl) is not null;
    public string? AccessKey => _accessKey;

    /// <summary>Présence ou liste changée : toujours levé sur le fil de l'interface.</summary>
    public event Action? Changed;

    private MobileCore(MobileSettings settings, DeviceIdentity identity, string? accessKey) => (Settings, Identity, _accessKey) = (settings, identity, accessKey);

    public static async Task<MobileCore> LoadAsync()
    {
        var protector = await KeystoreProtector.CreateAsync();
        var path = Path.Combine(Folder, "identite.bin");
        DeviceIdentity identity;
        try { identity = DeviceIdentity.LoadOrCreate(path, protector); }
        catch (CryptographicException)
        {
            // Coffre réinitialisé (restauration, changement de verrouillage) : nouvelle identité, les PC redemanderont un code.
            File.Move(path, path + ".ancien", true);
            identity = DeviceIdentity.LoadOrCreate(path, protector);
        }
        MobileSettings settings;
        try { settings = File.Exists(SettingsPath) ? JsonSerializer.Deserialize<MobileSettings>(File.ReadAllBytes(SettingsPath)) ?? new() : new(); }
        catch (JsonException) { settings = new(); }
        var core = new MobileCore(settings, identity, await SecureStorage.Default.GetAsync(AccessKeyName));
        Current = core;
        if (core.Configured) core.StartSignaling();
        return core;
    }

    public PresenceState? PresenceOf(string id) => _presence.TryGetValue(id, out var s) ? s : null;
    public PresenceGuard GuardOf(string id) => _guards.GetValueOrDefault(id);
    public MobileComputer? Saved(string id) => Settings.Computers.FirstOrDefault(c => c.Id == id);

    private void Raise() => MainThread.BeginInvokeOnMainThread(() => Changed?.Invoke());

    private void Save(MobileSettings settings)
    {
        Settings = settings;
        File.WriteAllBytes(SettingsPath + ".tmp", JsonSerializer.SerializeToUtf8Bytes(settings));
        File.Move(SettingsPath + ".tmp", SettingsPath, true);
        _ = Signaling?.WatchAsync(settings.Computers.Select(c => c.Id));
        Raise();
    }

    public async Task ConfigureAsync(string serverUrl, string? accessKey, string deviceName)
    {
        if (string.IsNullOrWhiteSpace(accessKey)) SecureStorage.Default.Remove(AccessKeyName);
        else await SecureStorage.Default.SetAsync(AccessKeyName, accessKey.Trim());
        _accessKey = string.IsNullOrWhiteSpace(accessKey) ? null : accessKey.Trim();
        Save(Settings with { ServerUrl = serverUrl.Trim(), DeviceName = string.IsNullOrWhiteSpace(deviceName) ? Settings.DeviceName : deviceName.Trim() });
        StartSignaling();
    }

    public void Remember(MobileComputer computer) => Save(Settings with { Computers = [.. Settings.Computers.Where(c => c.Id != computer.Id), computer] });
    public void Forget(string id) => Save(Settings with { Computers = [.. Settings.Computers.Where(c => c.Id != id)] });

    /// <summary>Ce téléphone n'accepte aucune connexion : il ne fait que contrôler.</summary>
    private void StartSignaling()
    {
        if (Signaling is { } old) { Signaling = null; _ = old.DisposeAsync().AsTask(); }
        _presence.Clear();
        if (ServerEndpoint.Normalize(Settings.ServerUrl) is not { } url) { Raise(); return; }
        var s = new SignalingClient(Identity, new ServerEndpoint(url, _accessKey), acceptsConnections: false);
        s.ConnectionChanged += () => { if (s == Signaling && !s.IsConnected) _presence.Clear(); Raise(); };
        s.PresenceChanged += (id, state) => { _presence[id] = state; Raise(); };
        s.GuardChanged += (id, guard) => { _guards[id] = guard; Raise(); };
        _ = s.WatchAsync(Settings.Computers.Select(c => c.Id));
        Signaling = s;
        s.Start();
        Raise();
    }

    public void Resumed() => Signaling?.Reconnect();

    public RemoteSession CreateSession(string id, ICredentialPrompt prompt) =>
        new(Identity, ct => Signaling?.ConnectAsync(id, ct) ?? throw new SignalingException("Aucun serveur configuré."), id, Saved(id)?.PublicKey, Settings.DeviceName, prompt);

    /// <summary>Réveil par le réseau : directement si le téléphone est sur le même réseau, et par les autres PC allumés.</summary>
    public async Task<int> WakeAsync(MobileComputer target)
    {
        try { await WakeOnLan.SendAsync(target.MacAddresses); } catch (Exception e) when (e is System.Net.Sockets.SocketException or IOException) { }
        var asked = 0;
        foreach (var relay in Settings.Computers.Where(c => c.Id != target.Id && PresenceOf(c.Id) is PresenceState.Online or PresenceState.Locked))
            if (Signaling is { } s && await s.RequestWakeAsync(relay.Id, target.MacAddresses)) asked++;
        return asked;
    }
}
