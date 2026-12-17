using PerrScale.Core.Rendering;

namespace PerrScale.Client;

public sealed class RenderServeException(string message) : Exception(message);

public enum ServeStage { Preparing, Sending, Starting, Rendering, Done, Failed, Stopped }

/// <param name="Done">Octets ou images faits, selon l'étape.</param>
/// <param name="LastFrame">Dernière image rapatriée sur cet ordinateur.</param>
public sealed record ServeProgress(ServeStage Stage, string Message, long Done = 0, long Total = 0, string? LastFrame = null, string[]? Devices = null);

/// <summary>Serveur de rendu, côté contrôleur : envoie ce qui manque au PC, lance le rendu, puis rapatrie les images au fil de l'eau.</summary>
public sealed class RenderServerClient(RemoteSession session)
{
    private async Task<ServeReply> AskAsync(ServeRequest request, CancellationToken ct)
    {
        var reply = await session.ServeAsync(request, ct);
        return reply.Error is { } error ? throw new RenderServeException(error) : reply;
    }

    public Task<ServeReply> InfoAsync(CancellationToken ct = default) => AskAsync(new(0, ServeOp.Info), ct);

    /// <summary>Envoie les fichiers que le PC n'a pas déjà, puis lance le rendu.</summary>
    /// <returns>Le nom du rendu sur le PC, pour le suivre.</returns>
    public async Task<string> SubmitAsync(ServeJob job, string root, Action<ServeProgress> report, CancellationToken ct = default)
    {
        report(new(ServeStage.Preparing, "Préparation du rendu sur le PC"));
        var reply = await AskAsync(new(0, ServeOp.Submit, Submit: job), ct);
        var missing = (reply.Missing ?? []).ToHashSet();
        var files = job.Files.Where(f => missing.Contains(f.Sha256)).DistinctBy(f => f.Sha256).ToList();
        long total = files.Sum(f => f.Size), sent = 0;
        var kept = job.Files.Length - job.Files.Count(f => missing.Contains(f.Sha256));
        foreach (var f in files)
        {
            var start = sent;
            var message = $"Envoi de {f.Path}" + (kept > 0 ? $" · {kept} {(kept == 1 ? "fichier déjà présent" : "fichiers déjà présents")} sur le PC" : "");
            await (session.Files ?? throw new IOException("La connexion à l'ordinateur est coupée."))
                .UploadAsync(Path.Combine(root, f.Path), $@"{reply.Inbox}\{f.Sha256}", overwrite: true, new Immediate(p => report(new(ServeStage.Sending, message, start + p.Item1, total))), ct);
            sent += f.Size;
        }
        report(new(ServeStage.Starting, files.Count == 0 ? "Tous les fichiers sont déjà sur le PC. Lancement de Blender" : "Vérification des fichiers et lancement de Blender"));
        await AskAsync(new(0, ServeOp.Start, reply.Job), ct);
        return reply.Job!;
    }

    /// <summary>Suit le rendu et rapatrie chaque image terminée dans localFolder, jusqu'à la fin du rendu.</summary>
    /// <param name="have">Images déjà rapatriées, pour reprendre un suivi interrompu.</param>
    public async Task<ServeState> FollowAsync(string job, string localFolder, Action<ServeProgress> report, int have = 0, CancellationToken ct = default)
    {
        Directory.CreateDirectory(localFolder);
        string? last = null;
        while (true)
        {
            ServeReply reply;
            try { reply = await AskAsync(new(0, ServeOp.Status, job, Since: have), ct); }
            catch (IOException)
            {
                // La session se reconnecte d'elle-même ; le rendu, lui, continue sur le PC.
                report(new(ServeStage.Rendering, "Connexion perdue : nouvelle tentative…", have, 0, last));
                await Task.Delay(2000, ct);
                continue;
            }
            var state = reply.State!;
            foreach (var frame in reply.Frames ?? [])
            {
                if (frame.Name.Contains('\\') || !ServeRules.IsSafePath(frame.Name)) throw new RenderServeException($"Nom d'image refusé : {frame.Name}");
                var local = Path.Combine(localFolder, frame.Name);
                try { await (session.Files ?? throw new IOException("Connexion coupée.")).DownloadAsync($@"{reply.Output}\{frame.Name}", local, overwrite: true, null, ct); }
                catch (IOException) when (!ct.IsCancellationRequested) { break; } // reprise au tour suivant, à partir de cette image
                have++;
                last = local;
                report(Progress(state, have, last));
            }
            report(Progress(state, have, last));
            if (state.Finished && have >= reply.Count) return state;
            if ((reply.Frames?.Length ?? 0) == 0) await Task.Delay(1200, ct);
        }
    }

    public Task StopAsync(string job, CancellationToken ct = default) => AskAsync(new(0, ServeOp.Stop, job), ct);

    private static ServeProgress Progress(ServeState state, int have, string? last)
    {
        var stage = state.Phase switch
        {
            ServePhase.Done => ServeStage.Done,
            ServePhase.Failed => ServeStage.Failed,
            ServePhase.Stopped => ServeStage.Stopped,
            ServePhase.Starting => ServeStage.Starting,
            _ => ServeStage.Rendering
        };
        var message = stage == ServeStage.Rendering
            ? $"{have} {(have == 1 ? "image reçue" : "images reçues")}{(state.Total > 0 ? $" sur {state.Total}" : "")}"
            : state.Message ?? "";
        if (stage == ServeStage.Rendering && state.Message?.StartsWith("Le rendu ne donne plus", StringComparison.Ordinal) == true) message = state.Message;
        return new(stage, message, have, state.Total, last, state.Devices);
    }

    private sealed class Immediate(Action<(long, long)> action) : IProgress<(long, long)> { public void Report((long, long) value) => action(value); }
}
