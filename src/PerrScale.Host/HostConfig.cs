using System.Security.Cryptography;
using System.Text.Json.Serialization;
using PerrScale.Core;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;

namespace PerrScale.Host;

public sealed record TrustedDevice(string Id, byte[] PublicKey, string Name, SessionPermissions Permissions, DateTimeOffset Added)
{
    public DateTimeOffset? LastSeen { get; init; }

    /// <summary>Jusqu'à cette date, le second facteur n'est pas redemandé à cet appareil.</summary>
    public DateTimeOffset? MfaUntil { get; init; }
}

/// <summary>Réglages d'accès de l'ordinateur hôte. Immuable : chaque modification produit une nouvelle version.</summary>
public sealed record HostConfig
{
    /// <summary>Interrupteur général de l'accès non assisté : mot de passe permanent et appareils de confiance.</summary>
    public bool UnattendedEnabled { get; init; }
    public PasswordVerifier? UnattendedPassword { get; init; }

    public byte[]? TotpSecret { get; init; }
    public long LastTotpStep { get; init; }
    public int MfaRememberHours { get; init; }

    /// <summary>Demande une confirmation à l'écran même quand le code de connexion est correct.</summary>
    public bool ConfirmAttended { get; init; }

    /// <summary>Un appareil authentifié par le mot de passe permanent peut s'enregistrer comme appareil de confiance.</summary>
    public bool AllowEnrollment { get; init; } = true;
    public SessionPermissions DefaultPermissions { get; init; } = SessionPermissions.All;
    public bool KeepAwake { get; init; }

    /// <summary>Cet ordinateur a accepté l'écran de verrouillage PerrScale et le mot de passe qui le lève sur place.</summary>
    public bool ShieldAccepted { get; init; }
    /// <summary>Mot de passe propre au verrou, demandé seulement s'il n'y a pas de mot de passe permanent.</summary>
    public PasswordVerifier? ShieldPassword { get; init; }
    /// <summary>Ce qui lève le verrou sur place : le mot de passe de l'accès à distance, sinon celui du verrou.</summary>
    [JsonIgnore] public PasswordVerifier? ShieldVerifier => UnattendedPassword ?? ShieldPassword;
    [JsonIgnore] public bool ShieldReady => ShieldAccepted && ShieldVerifier is not null;

    public TrustedDevice[] Trusted { get; init; } = [];

    public TrustedDevice? FindTrusted(byte[] publicKey) => Trusted.FirstOrDefault(t => t.PublicKey.AsSpan().SequenceEqual(publicKey));

    public HostConfig WithTrusted(TrustedDevice device) => this with { Trusted = [.. Trusted.Where(t => t.Id != device.Id), device] };
    public HostConfig Without(string deviceId) => this with { Trusted = [.. Trusted.Where(t => t.Id != deviceId)] };
}

/// <summary>
/// Fichier de configuration chiffré (DPAPI). Surveille ses modifications : une révocation faite depuis la fenêtre de
/// configuration du service prend effet immédiatement dans le service.
/// </summary>
public sealed class HostConfigStore : IDisposable
{
    private readonly string _path;
    private readonly ISecretProtector _protector;
    private readonly object _gate = new();
    private readonly Timer _watch;
    private DateTime _stamp;
    private HostConfig _current = new();

    public HostConfigStore(string path, ISecretProtector protector)
    {
        (_path, _protector) = (path, protector);
        if (File.Exists(path)) _current = Read();
        _stamp = Stamp();
        _watch = new Timer(_ => Reload(), null, 1000, 1000);
    }

    public HostConfig Current { get { lock (_gate) return _current; } }
    public event Action<HostConfig>? Changed;

    public HostConfig Update(Func<HostConfig, HostConfig> change)
    {
        HostConfig updated;
        lock (_gate)
        {
            if (Stamp() != _stamp) _current = Read(); // ne pas écraser une modification faite par l'autre processus
            updated = change(_current);
            AtomicFile.WriteAllBytes(_path, _protector.Protect(Json.Write(updated)));
            _current = updated;
            _stamp = Stamp();
        }
        Changed?.Invoke(updated);
        return updated;
    }

    private void Reload()
    {
        HostConfig config;
        lock (_gate)
        {
            var stamp = Stamp();
            if (stamp == _stamp) return;
            try { config = _current = File.Exists(_path) ? Read() : new HostConfig(); }
            catch (Exception e) when (e is IOException or CryptographicException or InvalidDataException or UnauthorizedAccessException) { return; }
            _stamp = stamp;
        }
        Changed?.Invoke(config);
    }

    private DateTime Stamp() => File.GetLastWriteTimeUtc(_path);
    private HostConfig Read() => Json.Read<HostConfig>(_protector.Unprotect(File.ReadAllBytes(_path)));
    public void Dispose() => _watch.Dispose();
}
