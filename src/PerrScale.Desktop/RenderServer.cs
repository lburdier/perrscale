using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using PerrScale.Core.Files;
using PerrScale.Core.Protocol;
using PerrScale.Core.Rendering;
using Vortice.DXGI;

namespace PerrScale.Desktop;

/// <summary>
/// Serveur de rendu, côté PC qui calcule. Tout se passe dans « PerrScale Rendu » de l'utilisateur connecté :
/// cache\        fichiers reçus, nommés par leur empreinte, gardés pour les rendus suivants ;
/// serveur\nom\  un rendu : le projet (liens vers le cache, sans copie), les images, l'état et le journal de Blender.
/// Blender est lancé sous le compte de l'utilisateur, dans une fenêtre visible : la personne devant le PC voit ce qui calcule.
/// </summary>
public sealed class RenderServer(DesktopSessionOptions options)
{
    public const string Folder = "serveur", Cache = "cache", Inbox = "arrivee", Launcher = "LANCER.bat";
    /// <summary>Un fichier du cache inutilisé depuis ce délai est effacé.</summary>
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromDays(60);
    /// <summary>Une image n'est annoncée qu'une fois Blender sorti du fichier depuis ce délai.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(1.5);

    private sealed class Refused(string message) : Exception(message);
    private const string NoBlender = "Blender est introuvable sur ce PC. Installez-le, ou décompressez une version portable sur son Bureau ou dans « PerrScale Rendu\\logiciels ».";

    public ServeReply Handle(ServeRequest request)
    {
        try
        {
            return options.FileAccess.Run(() => request.Op switch
            {
                ServeOp.Info => Info(request),
                ServeOp.Submit => Submit(request),
                ServeOp.Start => Start(request),
                ServeOp.Status => Status(request),
                ServeOp.Stop => Stop(request),
                _ => throw new Refused("Demande inconnue.")
            });
        }
        catch (Exception e) when (e is Refused or Win32Exception or InvalidDataException || FileServer.IsFileError(e)) { return new(request.Id, request.Op, e.Message); }
    }

    private string Home()
    {
        var (_, home) = options.FileAccess.KnownFolders().FirstOrDefault(f => f.Label == RenderScripts.RootPlace);
        return string.IsNullOrEmpty(home) ? throw new Refused("Aucun utilisateur n'est connecté : ouvrez d'abord la session Windows.") : home;
    }

    private string Root() => Path.Combine(Home(), RenderScripts.RootFolder);

    private string JobFolder(string? job)
    {
        if (!ServeRules.IsJobName(job)) throw new Refused("Rendu inconnu.");
        var folder = Path.Combine(Root(), Folder, job!);
        return Directory.Exists(folder) ? folder : throw new Refused("Ce rendu n'existe plus sur le PC.");
    }

    // ---------------------------------------------------------------- demandes

    private ServeReply Info(ServeRequest r) => new(r.Id, r.Op) { Blender = FindBlender(Home()), Gpus = Gpus() };

    private ServeReply Submit(ServeRequest r)
    {
        var job = r.Submit ?? throw new Refused("Aucun rendu à préparer.");
        if (ServeRules.Check(job) is { } error) throw new Refused(error);
        // Avant d'envoyer des gigaoctets : sans Blender, inutile.
        if (FindBlender(Home()) is null) throw new Refused(NoBlender);
        var root = Root();
        var cache = Path.Combine(root, Cache);
        var inbox = Path.Combine(cache, Inbox);
        Directory.CreateDirectory(inbox);
        Prune(cache, inbox);

        var jobs = Path.Combine(root, Folder);
        var name = $"{ServeRules.FolderName(job.Name)}-{DateTime.Now:yyyyMMdd-HHmmss}";
        for (var n = 2; Directory.Exists(Path.Combine(jobs, name)); n++) name = $"{ServeRules.FolderName(job.Name)}-{DateTime.Now:yyyyMMdd-HHmmss}-{n}";
        var folder = Directory.CreateDirectory(Path.Combine(jobs, name)).FullName;
        File.WriteAllBytes(Path.Combine(folder, "travail.json"), Json.Write(job));

        var missing = job.Files.Where(f => !IsCached(Path.Combine(cache, f.Sha256), f.Size)).Select(f => f.Sha256).Distinct().ToArray();
        return new(r.Id, r.Op) { Job = name, Missing = missing, Inbox = inbox };
    }

    private ServeReply Start(ServeRequest r)
    {
        var folder = JobFolder(r.Job);
        if (File.Exists(Path.Combine(folder, "lancement.json"))) throw new Refused("Ce rendu est déjà lancé.");
        var job = Json.Read<ServeJob>(File.ReadAllBytes(Path.Combine(folder, "travail.json")));
        var home = Home();
        var blender = FindBlender(home) ?? throw new Refused(NoBlender);
        var cache = Path.Combine(Root(), Cache);
        var inbox = Path.Combine(cache, Inbox);

        // Les fichiers arrivés ne rejoignent le cache qu'une fois leur empreinte vérifiée.
        foreach (var f in job.Files.DistinctBy(f => f.Sha256))
        {
            var cached = Path.Combine(cache, f.Sha256);
            if (IsCached(cached, f.Size)) { Touch(cached); File.SetAttributes(cached, FileAttributes.ReadOnly); continue; }
            var arrived = Path.Combine(inbox, f.Sha256);
            if (!File.Exists(arrived)) throw new Refused($"Fichier jamais reçu : {f.Path}");
            string hash;
            using (var s = new FileStream(arrived, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan)) hash = ServeManifest.Hash(s);
            if (hash != f.Sha256 || new FileInfo(arrived).Length != f.Size) { File.Delete(arrived); throw new Refused($"Fichier altéré pendant l'envoi : {f.Path}"); }
            File.Move(arrived, cached, true);
            // En lecture seule : un programme qui écrirait dans le projet ne peut pas abîmer le cache, dont il partage le contenu.
            File.SetAttributes(cached, FileAttributes.ReadOnly);
        }

        // Le projet : des liens vers le cache, instantanés et sans place prise, effacés à la fin du rendu.
        var project = Path.Combine(folder, "projet");
        foreach (var f in job.Files)
        {
            var target = Path.GetFullPath(Path.Combine(project, f.Path));
            if (!target.StartsWith(project + '\\', StringComparison.OrdinalIgnoreCase)) throw new Refused($"Chemin refusé : {f.Path}");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var cached = Path.Combine(cache, f.Sha256);
            if (!CreateHardLinkW(target, cached, 0)) { File.Copy(cached, target); File.SetAttributes(target, FileAttributes.Normal); }
        }

        foreach (var (file, content) in Scripts()) File.WriteAllBytes(Path.Combine(folder, file), content);
        Directory.CreateDirectory(Path.Combine(folder, "sortie"));
        WriteState(folder, new ServeState(ServePhase.Starting, "Lancement de Blender"));
        File.WriteAllBytes(Path.Combine(folder, "lancement.json"), Json.Write(new
        {
            job.Name, Blender = blender, Scene = Path.Combine(project, job.Scene), job.Frames, job.FirstFrame, job.LastFrame, job.Device
        }));
        options.RunScript(Path.Combine(folder, Launcher), folder, new Dictionary<string, string>());
        return new(r.Id, r.Op) { Job = r.Job };
    }

    private ServeReply Status(ServeRequest r)
    {
        var folder = JobFolder(r.Job);
        var state = ReadState(folder) ?? new ServeState(ServePhase.Starting, "En attente des fichiers");
        if (!state.Finished && File.Exists(Path.Combine(folder, "lancement.json")) && DateTime.TryParse(state.Updated, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var updated)
            && DateTime.UtcNow - updated.ToUniversalTime() > TimeSpan.FromSeconds(45))
            state = state with { Message = "Le rendu ne donne plus de nouvelles : sa fenêtre a peut-être été fermée sur le PC." };

        // Ordre d'écriture, puis de nom : une image terminée s'ajoute toujours à la fin de la liste déjà annoncée.
        var output = Path.Combine(folder, "sortie");
        var settled = DateTime.UtcNow - Settle;
        var frames = Directory.Exists(output)
            ? new DirectoryInfo(output).EnumerateFiles().Where(f => f.Length > 0 && (state.Finished || f.LastWriteTimeUtc < settled))
                .OrderBy(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, StringComparer.Ordinal).ToList()
            : [];
        var since = Math.Clamp(r.Since, 0, frames.Count);
        return new(r.Id, r.Op)
        {
            Job = r.Job, State = state, Count = frames.Count, Output = output,
            Frames = [.. frames.Skip(since).Take(ServeRules.MaxFramesPerReply).Select(f => new ServeFrame(f.Name, f.Length))]
        };
    }

    private ServeReply Stop(ServeRequest r)
    {
        var folder = JobFolder(r.Job);
        Directory.CreateDirectory(Path.Combine(folder, "ordres"));
        File.WriteAllText(Path.Combine(folder, "ordres", "arreter"), "");
        // Pas encore lancé : il n'y a personne pour lire l'ordre.
        if (!File.Exists(Path.Combine(folder, "lancement.json"))) WriteState(folder, new ServeState(ServePhase.Stopped, "Rendu annulé avant son lancement."));
        return new(r.Id, r.Op) { Job = r.Job };
    }

    // ---------------------------------------------------------------- fichiers

    private static bool IsCached(string path, long size) { var f = new FileInfo(path); return f.Exists && f.Length == size; }

    /// <summary>La date d'écriture d'un fichier du cache marque son dernier usage.</summary>
    private static void Touch(string path) { try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (Exception e) when (FileServer.IsFileError(e)) { } }

    private static void Prune(string cache, string inbox)
    {
        var now = DateTime.UtcNow;
        foreach (var f in new DirectoryInfo(cache).EnumerateFiles().Where(f => now - f.LastWriteTimeUtc > CacheLifetime).ToList())
            try { f.Attributes = FileAttributes.Normal; f.Delete(); } catch (Exception e) when (FileServer.IsFileError(e)) { }
        foreach (var f in new DirectoryInfo(inbox).EnumerateFiles().Where(f => now - f.LastWriteTimeUtc > TimeSpan.FromDays(2)).ToList())
            try { f.Delete(); } catch (Exception e) when (FileServer.IsFileError(e)) { }
    }

    private static ServeState? ReadState(string folder)
    {
        var path = Path.Combine(folder, "etat.json");
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var m = new MemoryStream();
                s.CopyTo(m);
                return Json.Read<ServeState>(m.ToArray());
            }
            catch (Exception e) when (e is IOException or InvalidDataException) { Thread.Sleep(40); } // le script le remplace au même instant
        }
        return null;
    }

    private static void WriteState(string folder, ServeState state) => File.WriteAllBytes(Path.Combine(folder, "etat.json"), Json.Write(state with { Updated = DateTime.UtcNow.ToString("o") }));

    private static IEnumerable<(string File, byte[] Content)> Scripts()
    {
        var assembly = typeof(RenderScripts).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("serveur.", StringComparison.Ordinal)))
        {
            using var s = assembly.GetManifestResourceStream(name)!;
            using var m = new MemoryStream();
            s.CopyTo(m);
            yield return (name["serveur.".Length..], m.ToArray());
        }
        yield return (Launcher, System.Text.Encoding.ASCII.GetBytes(
            "@echo off\r\nchcp 65001 >nul\r\n\"%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoProfile -ExecutionPolicy Bypass -File \"%~dp0perrscale-serveur.ps1\"\r\n"));
    }

    // ---------------------------------------------------------------- ce PC

    /// <summary>Même ordre que le mode rendu : logiciels déjà envoyés, Bureau et Téléchargements, puis la version installée la plus récente.</summary>
    public static string? FindBlender(string home)
    {
        static IEnumerable<string> Folders(string parent, string pattern)
        {
            try { return Directory.Exists(parent) ? Directory.EnumerateDirectories(parent, pattern).Order(StringComparer.OrdinalIgnoreCase).ToList() : []; }
            catch (Exception e) when (FileServer.IsFileError(e)) { return []; }
        }
        static string? In(string folder)
        {
            var direct = Path.Combine(folder, "blender.exe");
            return File.Exists(direct) ? direct : Folders(folder, "*").Select(d => Path.Combine(d, "blender.exe")).FirstOrDefault(File.Exists);
        }
        var portable = Folders(Path.Combine(home, RenderScripts.RootFolder, "logiciels"), "*")
            .Concat(new[] { @"Desktop", @"Downloads", @"OneDrive\Desktop", @"OneDrive\Bureau" }.SelectMany(p => Folders(Path.Combine(home, p), "blender*")));
        foreach (var folder in portable) if (In(folder) is { } found) return found;

        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Blender Foundation");
        return Folders(installed, "Blender *")
            .Select(d => (Path: Path.Combine(d, "blender.exe"), Version: Version.TryParse(Path.GetFileName(d)["Blender ".Length..], out var v) ? v : new Version()))
            .Where(b => File.Exists(b.Path)).OrderByDescending(b => b.Version).Select(b => b.Path).FirstOrDefault();
    }

    public static ServeGpu[] Gpus()
    {
        var result = new List<ServeGpu>();
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
                using (adapter)
                {
                    var d = adapter.Description1;
                    if ((d.Flags & AdapterFlags.Software) != 0 || d.VendorId == 0x1414) continue; // pilote de base de Microsoft
                    result.Add(new(d.Description.Trim(), (long)(ulong)d.DedicatedVideoMemory));
                }
        }
        catch (SharpGen.Runtime.SharpGenException) { }
        return [.. result];
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string fileName, string existingFileName, nint securityAttributes);
}
