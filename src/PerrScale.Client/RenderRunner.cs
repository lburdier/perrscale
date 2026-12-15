using System.Text;
using PerrScale.Core.Files;
using PerrScale.Core.Protocol;
using PerrScale.Core.Rendering;

namespace PerrScale.Client;

/// <summary>
/// Pilote un rendu sur l'ordinateur distant. Le travail est fait là-bas par des scripts autonomes : il continue si la connexion
/// se coupe, et cette classe ne fait ensuite que lire « etat.json » et déposer des ordres.
/// </summary>
public sealed class RenderRunner(RemoteSession session, HttpClient http, string? token, string api = SwissTransferClient.DefaultApi)
{
    private static readonly byte[] EmptyOrder = "ok"u8.ToArray();
    private FileClient Files => session.Files ?? throw new IOException("L'ordinateur distant n'est pas connecté.");

    /// <summary>Emballe, envoie et démarre la récupération. <paramref name="report"/> suit l'étape en cours sur cet ordinateur.</summary>
    /// <returns>Dossier du rendu sur le PC distant.</returns>
    public async Task<string> StartAsync(RenderSettings settings, Action<RenderStatus> report, CancellationToken ct = default)
    {
        Validate(settings);
        var temp = Directory.CreateTempSubdirectory("perrscale-rendu").FullName;
        try
        {
            var swiss = new SwissTransferClient(http, token, api);
            long? account = null;
            if (settings.ResultTransfer == RenderTransfer.SwissTransfer || settings is { Source: not null, ProjectTransfer: RenderTransfer.SwissTransfer })
            {
                report(new(RenderPhase.Preparing, "Vérification du jeton SwissTransfer"));
                account = await swiss.VerifyAsync(ct); // avant d'emballer des gigaoctets pour rien
            }

            var root = await RemoteRootAsync(ct);
            var folder = $@"{root}\{FolderName(settings.Name, DateTime.Now)}";

            string? link = null, linkPassword = null, hash = null;
            if (settings.Source is { } source)
            {
                var package = Path.Combine(temp, "projet.zip");
                hash = await RenderPackage.CreateAsync(source, settings.PortableSoftware, package, Throttled("Préparation du projet"), ct);
                if (settings.ProjectTransfer == RenderTransfer.SwissTransfer)
                {
                    // Le lien circule sur un service tiers : un mot de passe aléatoire le rend inutilisable par quelqu'un d'autre.
                    linkPassword = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12));
                    link = await swiss.UploadAsync(package, account, new SwissTransferOptions($"{settings.Name} - projet", 1, 20, linkPassword), Throttled("Dépôt du projet sur SwissTransfer"), ct);
                }
                else await SendAsync(package, $@"{folder}\reception\projet.zip", Throttled("Envoi direct du projet"), ct);
            }
            else
            {
                link = SwissTransferClient.ParseLink(settings.ExistingLink)!;
                linkPassword = settings.ExistingLinkPassword;
                report(new(RenderPhase.Preparing, "Vérification du lien SwissTransfer"));
                await swiss.GetLinkAsync(link, linkPassword, ct);
            }

            report(new(RenderPhase.Preparing, "Envoi des scripts de rendu"));
            var job = new RenderJobFile(settings.Name, api, link, linkPassword, hash, settings.AutoStart, settings.ResultTransfer, settings.ResultPassword, settings.ValidityDays, account, settings.ExpectedFrames);
            foreach (var (path, content) in RenderScripts.Build(settings, job))
            {
                var local = Path.Combine(temp, Path.GetFileName(path));
                await File.WriteAllBytesAsync(local, content, ct);
                await SendAsync(local, $@"{folder}\{path}", null, ct);
            }
            await LaunchAsync(folder, RenderStep.Fetch, ct);
            return folder;
        }
        finally { try { Directory.Delete(temp, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }

        IProgress<(long, long)> Throttled(string message)
        {
            var last = 0L;
            return new Immediate(p =>
            {
                if (Environment.TickCount64 - last < 250 && p.Item1 != p.Item2) return;
                last = Environment.TickCount64;
                report(new(RenderPhase.Preparing, message, p.Item1, p.Item2));
            });
        }
    }

    private sealed class Immediate(Action<(long, long)> action) : IProgress<(long, long)> { public void Report((long, long) value) => action(value); }

    private static void Validate(RenderSettings s)
    {
        if (s.Source is null && SwissTransferClient.ParseLink(s.ExistingLink) is null) throw new ArgumentException("Choisissez un projet, ou collez un lien SwissTransfer valide.");
        if (s.Tool == RenderTool.Command && string.IsNullOrWhiteSpace(s.Command)) throw new ArgumentException("Indiquez la commande à exécuter.");
        if (s.FirstFrame > s.LastFrame) throw new ArgumentException("La première image doit précéder la dernière.");
        if (s.Tool == RenderTool.Blender && s.Source is { } source && RenderPackage.Scenes(source).Length == 0) throw new ArgumentException("Aucune scène .blend dans ce projet.");
    }

    /// <summary>Nom court et sans caractère piégeux : il se retrouve dans des chemins et des scripts .bat.</summary>
    public static string FolderName(string name, DateTime now)
    {
        var plain = new string([.. name.Normalize(NormalizationForm.FormD).Where(char.IsAscii).Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]).Trim('-');
        while (plain.Contains("--")) plain = plain.Replace("--", "-");
        if (plain.Length > 32) plain = plain[..32].TrimEnd('-');
        return $"{(plain.Length == 0 ? "rendu" : plain)}-{now:yyyyMMdd-HHmmss}";
    }

    private async Task<string> RemoteRootAsync(CancellationToken ct)
    {
        var places = await Files.ListAsync("", ct);
        var home = places.Entries?.FirstOrDefault(e => e.Name == RenderScripts.RootPlace)?.Path ?? throw new IOException("Le dossier personnel de l'ordinateur distant est introuvable : une session Windows doit être ouverte.");
        return $@"{home.TrimEnd('\\')}\{RenderScripts.RootFolder}";
    }

    /// <summary>Envoi repris depuis le début si la connexion se coupe : la session se rétablit d'elle-même.</summary>
    private async Task SendAsync(string local, string remote, IProgress<(long, long)>? progress, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { await Files.UploadAsync(local, remote, overwrite: true, progress, ct); return; }
            catch (IOException) when (attempt < 4 && session.State != SessionState.Connected)
            {
                for (var i = 0; i < 120 && session.Files is null; i++) await Task.Delay(1000, ct);
            }
        }
    }

    public async Task LaunchAsync(string folder, RenderStep step, CancellationToken ct = default)
    {
        var answer = new TaskCompletionSource<RenderLaunched>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnAnswer(RenderLaunched r) { if (r.Folder == folder) answer.TrySetResult(r); }
        session.RenderLaunched += OnAnswer;
        try
        {
            await session.LaunchRenderAsync(new RenderLaunch(folder, step, token));
            RenderLaunched result;
            try { result = await answer.Task.WaitAsync(TimeSpan.FromSeconds(20), ct); }
            catch (TimeoutException) { throw new IOException("L'ordinateur distant n'a pas lancé le script. Sa version de PerrScale est peut-être trop ancienne."); }
            if (!result.Ok) throw new IOException(result.Error ?? "L'ordinateur distant a refusé de lancer le script.");
        }
        finally { session.RenderLaunched -= OnAnswer; }
    }

    /// <summary>État écrit par le script, ou null s'il n'a encore rien écrit.</summary>
    public async Task<RenderStatus?> ReadStatusAsync(string folder, CancellationToken ct = default)
    {
        var local = Path.Combine(Path.GetTempPath(), $"perrscale-etat-{Guid.NewGuid():n}.json");
        try
        {
            await Files.DownloadAsync($@"{folder}\etat.json", local, overwrite: true, null, ct);
            return Json.Read<RenderStatus>(await File.ReadAllBytesAsync(local, ct));
        }
        catch (IOException) when (session.Files is not null) { return null; }
        catch (InvalidDataException) { return null; }
        finally { File.Delete(local); }
    }

    public Task StartRenderAsync(string folder, CancellationToken ct = default) => OrderAsync(folder, "lancer", ct);
    public Task CancelAsync(string folder, CancellationToken ct = default) => OrderAsync(folder, "annuler", ct);

    private async Task OrderAsync(string folder, string order, CancellationToken ct)
    {
        var local = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(local, EmptyOrder, ct);
            await Files.UploadAsync(local, $@"{folder}\ordres\{order}", overwrite: true, null, ct);
        }
        finally { File.Delete(local); }
    }

    public Task FetchResultAsync(RenderStatus status, string localPath, IProgress<(long Done, long Total)>? progress, CancellationToken ct = default) =>
        Files.DownloadAsync(status.Result ?? throw new IOException("Aucun résultat à récupérer."), localPath, overwrite: true, progress, ct);
}
