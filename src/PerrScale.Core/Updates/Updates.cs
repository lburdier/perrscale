using System.Net;
using System.Security.Cryptography;
using PerrScale.Core.Protocol;

namespace PerrScale.Core.Updates;

/// <summary>Description d'une version publiée. C'est ce texte, et non l'exécutable seul, qui est signé : version et empreinte sont liées.</summary>
public sealed record UpdateManifest(string Version, string File, long Size, string Sha256, string? Notes, DateTimeOffset Published)
{
    public const string ManifestName = "mise-a-jour.json", SignatureName = "mise-a-jour.sig", ExecutableName = "PerrScale.exe";
}

/// <summary>
/// Signature ECDSA P-256 des versions. La clé privée ne quitte pas l'auteur (et le secret de son dépôt) ; la clé publique est
/// compilée dans l'application. Prendre le contrôle du dépôt GitHub ne suffit donc pas pour diffuser une fausse mise à jour.
/// </summary>
public static class UpdateSigning
{
    public static (string PrivatePem, string PublicKey) CreateKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key.ExportPkcs8PrivateKeyPem(), Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
    }

    public static string PublicKeyOf(string privatePem)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(privatePem);
        return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    }

    public static byte[] Sign(byte[] manifest, string privatePem)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(privatePem);
        return key.SignData(manifest, HashAlgorithmName.SHA256);
    }

    public static bool Verify(byte[] manifest, byte[] signature, string publicKey)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
            return key.VerifyData(manifest, signature, HashAlgorithmName.SHA256);
        }
        catch (Exception e) when (e is CryptographicException or FormatException) { return false; }
    }
}

public sealed class UpdateException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>Cherche et télécharge les versions publiées sur GitHub. N'envoie rien d'autre que la requête : ni identifiant, ni version.</summary>
public sealed class UpdateClient(HttpClient http, string repository, string publicKey, string site = "https://github.com")
{
    private const int MaxText = 64 * 1024;

    /// <returns>La version publiée si elle est plus récente et correctement signée, sinon null.</returns>
    public async Task<UpdateManifest?> CheckAsync(Version current, CancellationToken ct = default)
    {
        var latest = $"{site}/{repository}/releases/latest/download";
        var json = await GetAsync($"{latest}/{UpdateManifest.ManifestName}", ct);
        if (json is null) return null; // aucune version publiée
        var signature = await GetAsync($"{latest}/{UpdateManifest.SignatureName}", ct) ?? throw new UpdateException("La mise à jour publiée n'est pas signée : elle est ignorée.");
        if (!UpdateSigning.Verify(json, signature, publicKey)) throw new UpdateException("La signature de la mise à jour publiée est invalide : elle est ignorée.");
        UpdateManifest manifest;
        try { manifest = Json.Read<UpdateManifest>(json); } catch (InvalidDataException e) { throw new UpdateException("La mise à jour publiée est illisible.", e); }
        // Une ancienne version, même signée, ne doit jamais remplacer une plus récente.
        return Version.TryParse(manifest.Version, out var version) && version > current ? manifest : null;
    }

    public async Task DownloadAsync(UpdateManifest manifest, string destination, IProgress<(long Done, long Total)>? progress, CancellationToken ct = default)
    {
        var part = destination + ".part";
        try
        {
            using (var response = await http.GetAsync($"{site}/{repository}/releases/download/v{manifest.Version}/{UpdateManifest.ExecutableName}", HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if (!response.IsSuccessStatusCode) throw new UpdateException($"GitHub a refusé le téléchargement ({(int)response.StatusCode}).");
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                long done = 0;
                await using (var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 17, FileOptions.Asynchronous))
                {
                    var buffer = new byte[1 << 17];
                    int read;
                    while ((read = await source.ReadAsync(buffer, ct)) > 0)
                    {
                        if ((done += read) > manifest.Size) break; // plus gros qu'annoncé : inutile de continuer
                        hash.AppendData(buffer, 0, read);
                        await target.WriteAsync(buffer.AsMemory(0, read), ct);
                        progress?.Report((done, manifest.Size));
                    }
                }
                if (done != manifest.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new UpdateException("Le fichier téléchargé ne correspond pas à la version signée : il est supprimé.");
            }
            File.Move(part, destination, overwrite: true);
        }
        catch (HttpRequestException e) { throw new UpdateException("Téléchargement interrompu : " + e.Message, e); }
        finally { File.Delete(part); }
    }

    private async Task<byte[]?> GetAsync(string url, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode) throw new UpdateException($"GitHub a répondu par une erreur ({(int)response.StatusCode}).");
            if (response.Content.Headers.ContentLength > MaxText) throw new UpdateException("Réponse inattendue de GitHub.");
            return await response.Content.ReadAsByteArrayAsync(ct);
        }
        catch (HttpRequestException e) { throw new UpdateException("GitHub est injoignable : " + e.Message, e); }
    }
}

/// <summary>Remplace l'exécutable portable par la nouvelle version. Windows interdit d'écraser un programme ouvert, mais permet de le renommer.</summary>
public static class SelfReplace
{
    private const string OldSuffix = ".ancien";

    public static void Swap(string executable, string update)
    {
        var old = executable + OldSuffix;
        try
        {
            File.Move(executable, old, overwrite: true);
            try { File.Move(update, executable); }
            catch { File.Move(old, executable); throw; } // on ne laisse jamais le dossier sans programme
        }
        catch (UnauthorizedAccessException e) { throw new UpdateException("Le dossier de PerrScale est protégé en écriture : déplacez PerrScale.exe dans un dossier personnel, ou remplacez-le à la main.", e); }
    }

    public static void Clean(string executable)
    {
        try { File.Delete(executable + OldSuffix); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* encore ouvert : au prochain démarrage */ }
    }
}
