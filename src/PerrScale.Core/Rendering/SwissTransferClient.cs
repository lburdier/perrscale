using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PerrScale.Core.Rendering;

public sealed class SwissTransferException(string message, Exception? inner = null) : IOException(message, inner);

public sealed record SwissTransferFile(string Id, string Path, long Size);
public sealed record SwissTransferLink(string Id, SwissTransferFile[] Files, DateTimeOffset? Expires)
{
    public long TotalSize => Files.Sum(f => f.Size);
}

public sealed record SwissTransferOptions(string Title, int ValidityDays = 7, int MaxDownloads = 20, string? Password = null);

/// <summary>
/// SwissTransfer par la route authentifiée d'Infomaniak, celle de leurs propres applications : jeton de compte pour déposer,
/// aucun jeton pour télécharger. Le dépôt anonyme du site est protégé contre les robots ; il n'est volontairement pas utilisé ici.
/// </summary>
public sealed partial class SwissTransferClient(HttpClient http, string? token = null, string api = SwissTransferClient.DefaultApi)
{
    public const string DefaultApi = "https://swisstransfer.infomaniak.com/api/1";
    public const string TokenPage = "https://manager.infomaniak.com/v3/ng/profile/user/token/list";
    public const long MaxSize = 50L * 1000 * 1000 * 1000;
    public const int MinChunk = 10 * 1024 * 1024, MaxChunk = 50 * 1024 * 1024;

    [GeneratedRegex(@"^\s*(?:https://(?:www\.)?swisstransfer\.com/(?:[a-z]{2}/)?dl?/)?([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})/?(?:[?#].*)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex LinkPattern();

    public string Api => api;
    public static string? ParseLink(string? text) => LinkPattern().Match(text ?? "") is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant() : null;
    public static int ChunkSize(long size) => (int)Math.Clamp((size + 199) / 200, MinChunk, MaxChunk);

    /// <summary>Vérifie le jeton et renvoie l'identifiant du compte Infomaniak à utiliser pour déposer.</summary>
    public async Task<long?> VerifyAsync(CancellationToken ct = default)
    {
        var data = await CallAsync(HttpMethod.Get, "users/me?with=accounts", null, authenticated: true, ct: ct);
        return data.ValueKind == JsonValueKind.Object && data.TryGetProperty("accounts", out var accounts) && accounts.ValueKind == JsonValueKind.Array && accounts.GetArrayLength() > 0
            && accounts[0].TryGetProperty("id", out var id) && id.TryGetInt64(out var value) ? value : null;
    }

    public async Task<SwissTransferLink> GetLinkAsync(string linkId, string? password = null, CancellationToken ct = default)
    {
        var data = await CallAsync(HttpMethod.Get, $"links/{linkId}?with=transfer", null, password: password, ct: ct);
        try
        {
            var transfer = data.GetProperty("transfer");
            DateTimeOffset? expires = transfer.TryGetProperty("expires_at", out var e) && e.TryGetInt64(out var s) ? DateTimeOffset.FromUnixTimeSeconds(s) : null;
            return new(linkId, [.. transfer.GetProperty("files").EnumerateArray().Select(f => new SwissTransferFile(f.GetProperty("id").GetString()!, f.GetProperty("path").GetString()!, f.GetProperty("size").GetInt64()))], expires);
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException) { throw Unexpected(e); }
    }

    /// <summary>Dépose un fichier et renvoie l'identifiant du lien public.</summary>
    public async Task<string> UploadAsync(string file, long? account, SwissTransferOptions options, IProgress<(long Done, long Total)>? progress = null, CancellationToken ct = default)
    {
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var size = stream.Length;
        if (size > MaxSize) throw new SwissTransferException("SwissTransfer accepte 50 Go au maximum par dépôt. Utilisez le transfert direct.");

        var root = account is { } a ? $"accounts/{a}/transfers" : "transfers";
        var created = await CallAsync(HttpMethod.Post, root, new
        {
            title = options.Title, password = options.Password, language = "fr", expires_in_days = options.ValidityDays, max_download = options.MaxDownloads,
            files = new[] { new { path = Path.GetFileName(file), size, mime_type = "application/zip" } }, recipients = Array.Empty<string>()
        }, authenticated: true, ct: ct);

        string transfer, fileId;
        try { (transfer, fileId) = (created.GetProperty("id").GetString()!, created.GetProperty("files")[0].GetProperty("id").GetString()!); }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException) { throw Unexpected(e); }

        try
        {
            var target = $"transfers/{transfer}/files/{fileId}";
            var chunk = ChunkSize(size);
            var buffer = new byte[(int)Math.Min(chunk, size)];
            var etags = new List<object>();
            for (long done = 0; done < size;)
            {
                var part = buffer.AsMemory(0, (int)Math.Min(chunk, size - done));
                await stream.ReadExactlyAsync(part, ct);
                if (size <= chunk) await PutAsync(target, part, ct);
                else
                {
                    var index = etags.Count + 1;
                    etags.Add(new { etag = await PutAsync($"{target}/chunks/{index}", part, ct) ?? throw Unexpected(null), chunk_index = index });
                }
                done += part.Length;
                progress?.Report((done, size));
            }
            await CallAsync(HttpMethod.Patch, target, etags.Count == 0 ? null : new { etags }, authenticated: true, ct: ct);
            var completed = await CallAsync(HttpMethod.Patch, $"{root}/{transfer}", new { status = "completed" }, authenticated: true, ct: ct);
            return completed.ValueKind == JsonValueKind.Object && completed.TryGetProperty("link", out var link) && link.GetProperty("id").GetString() is { } id ? id : throw Unexpected(null);
        }
        catch
        {
            // Ne pas laisser un dépôt à moitié envoyé sur le compte.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await CallAsync(HttpMethod.Patch, $"{root}/{transfer}", new { status = "cancelled" }, authenticated: true, ct: timeout.Token); }
            catch (Exception e) when (e is IOException or OperationCanceledException) { }
            throw;
        }
    }

    /// <summary>Envoie un morceau vers l'adresse signée fournie par l'API. Le jeton n'est jamais transmis au serveur de stockage.</summary>
    private async Task<string?> PutAsync(string path, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var signed = await CallAsync(HttpMethod.Post, path, null, authenticated: true, ct: ct);
                using var content = new ReadOnlyMemoryContent(data);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                using var response = await http.PutAsync(signed.GetProperty("url").GetString(), content, ct);
                if (response.IsSuccessStatusCode) return response.Headers.TryGetValues("ETag", out var etag) ? etag.First() : null;
                if (attempt >= 4 || (int)response.StatusCode < 500) throw new SwissTransferException($"Le stockage SwissTransfer a refusé un morceau ({(int)response.StatusCode}).");
            }
            catch (Exception e) when (attempt < 4 && !ct.IsCancellationRequested && (e is HttpRequestException or TaskCanceledException || e.InnerException is HttpRequestException)) { }
            catch (HttpRequestException e) { throw new SwissTransferException("L'envoi vers SwissTransfer a été interrompu : " + e.Message, e); }
            await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
        }
    }

    private async Task<JsonElement> CallAsync(HttpMethod method, string path, object? body, bool authenticated = false, string? password = null, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(method, $"{api}/{path}");
        request.Headers.Accept.ParseAdd("application/json");
        if (authenticated) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? throw new SwissTransferException("Aucun jeton SwissTransfer n'est enregistré dans les réglages."));
        if (!string.IsNullOrEmpty(password)) request.Headers.TryAddWithoutValidation("Transfer-Password", password);
        if (body is not null) request.Content = JsonContent.Create(body, options: Protocol.Json.Options);
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, ct); }
        catch (HttpRequestException e) { throw new SwissTransferException("SwissTransfer est injoignable : " + e.Message, e); }
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            JsonElement root = default;
            try { if (text.Length > 0) root = JsonSerializer.Deserialize<JsonElement>(text); } catch (JsonException) { /* page d'erreur HTML */ }
            if (!response.IsSuccessStatusCode) throw new SwissTransferException(Explain(response.StatusCode, root));
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) ? data.Clone() : default;
        }
    }

    private static string Explain(HttpStatusCode status, JsonElement root)
    {
        var error = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object ? e : default;
        var code = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var c) ? " " + c : "";
        return status switch
        {
            HttpStatusCode.Unauthorized => "Le jeton SwissTransfer est refusé ou expiré.",
            HttpStatusCode.Forbidden => "SwissTransfer refuse l'accès : mot de passe du lien manquant, ou jeton sans les droits nécessaires.",
            HttpStatusCode.NotFound => "Ce lien SwissTransfer n'existe pas ou a expiré.",
            HttpStatusCode.TooManyRequests => "SwissTransfer limite le nombre de dépôts (5 par heure). Réessayez plus tard ou utilisez le transfert direct.",
            _ => $"SwissTransfer a répondu par une erreur ({(int)status}{code})."
        };
    }

    private static SwissTransferException Unexpected(Exception? inner) => new("Réponse inattendue de SwissTransfer : leur interface a peut-être changé. Utilisez le transfert direct en attendant.", inner);
}
