using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using PerrScale.Client;
using PerrScale.Core.Rendering;
using PerrScale.Desktop;
using Xunit.Abstractions;

namespace PerrScale.Tests;

public class RenderServeRulesTests
{
    [Theory]
    [InlineData("scène.blend", true)]
    [InlineData(@"textures\bois é.png", true)]
    [InlineData(@"..\secret.txt", false)]
    [InlineData(@"textures\..\..\x", false)]
    [InlineData(@"C:\Windows\x", false)]
    [InlineData(@"\\serveur\partage\x", false)]
    [InlineData(@"textures\CON.png", false)]
    [InlineData(@"a\b.", false)]
    [InlineData("", false)]
    public void Un_chemin_ne_sort_jamais_du_projet(string path, bool safe) => Assert.Equal(safe, ServeRules.IsSafePath(path));

    [Theory]
    [InlineData("scene.blend1", true)]
    [InlineData("scene.blend12", true)]
    [InlineData("scene.blend@", true)]
    [InlineData(@"rendu-perrscale\image_0001.png", true)]
    [InlineData(@".git\config", true)]
    [InlineData("scene.blend", false)]
    [InlineData("blender.blender", false)]
    [InlineData(@"textures\a.png", false)]
    public void Sauvegardes_et_rendus_recus_ne_partent_pas(string path, bool skipped) => Assert.Equal(skipped, ServeRules.Skipped(path));

    [Fact]
    public void Un_rendu_mal_forme_est_refuse()
    {
        var file = new ServeFile("scène.blend", 3, new string('a', 64));
        Assert.Null(ServeRules.Check(new ServeJob("essai", "scène.blend", [file])));
        Assert.NotNull(ServeRules.Check(new ServeJob("essai", "autre.blend", [file])));
        Assert.NotNull(ServeRules.Check(new ServeJob("essai", "scène.blend", [file, file])));
        Assert.NotNull(ServeRules.Check(new ServeJob("essai", "scène.blend", [file, new(@"..\x", 1, new string('b', 64))])));
        Assert.NotNull(ServeRules.Check(new ServeJob("essai", "scène.blend", [file with { Sha256 = "pas une empreinte" }])));
        Assert.NotNull(ServeRules.Check(new ServeJob("essai", "scène.blend", [file], ServeFrames.Range, 10, 2)));
    }

    [Fact]
    public void Les_empreintes_deja_calculees_ne_sont_pas_relues()
    {
        var dir = Directory.CreateTempSubdirectory("perrscale manifeste").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "textures"));
            Directory.CreateDirectory(Path.Combine(dir, ServeRules.OutputFolder));
            File.WriteAllText(Path.Combine(dir, "scène.blend"), "scène");
            File.WriteAllText(Path.Combine(dir, "scène.blend1"), "sauvegarde");
            File.WriteAllText(Path.Combine(dir, "textures", "bois.png"), "bois");
            File.WriteAllText(Path.Combine(dir, ServeRules.OutputFolder, "image_0001.png"), "déjà reçue");
            var cache = Path.Combine(dir, "..", Path.GetFileName(dir) + "-empreintes.json");

            var first = ServeManifest.Build(dir, null, cache);
            Assert.Equal(["scène.blend", @"textures\bois.png"], first.Select(f => f.Path).Order());
            Assert.Equal(Convert.ToHexString(SHA256.HashData("bois"u8)).ToLowerInvariant(), first.Single(f => f.Path.EndsWith("bois.png")).Sha256);

            // Une empreinte retenue sert tant que taille et date n'ont pas bougé : un contenu changé sans elles passerait inaperçu.
            var texture = Path.Combine(dir, "textures", "bois.png");
            var written = File.GetLastWriteTimeUtc(texture);
            File.WriteAllText(texture, "BOIS");
            File.SetLastWriteTimeUtc(texture, written);
            Assert.Equal(first, ServeManifest.Build(dir, null, cache));
            File.SetLastWriteTimeUtc(texture, written.AddSeconds(5));
            Assert.NotEqual(first.Single(f => f.Path.EndsWith("bois.png")).Sha256, ServeManifest.Build(dir, null, cache).Single(f => f.Path.EndsWith("bois.png")).Sha256);

            Assert.Equal(["scène.blend"], ServeManifest.Build(dir, ["scène.blend"], null).Select(f => f.Path));
            File.Delete(cache);
        }
        finally { Directory.Delete(dir, true); }
    }
}

[Collection("Rendu")]
public class RenderServerTests(ITestOutputHelper output)
{
    private static readonly string? Blender = Directory.Exists(@"C:\Program Files\Blender Foundation")
        ? RenderServer.FindBlender(Path.Combine(Path.GetTempPath(), "aucun dossier personnel")) : null;

    private sealed class ServeLab : IAsyncDisposable
    {
        public Lab Lab = null!;
        public RemoteSession Session = null!;
        public RenderServerClient Client = null!;
        public string Dir = Directory.CreateTempSubdirectory("perrscale serveur é").FullName; // accent et espace volontaires
        public readonly ConcurrentBag<Process> Processes = [];
        public string Home => Path.Combine(Dir, "Documents");
        public string Project => Path.Combine(Dir, "projet source");
        public string Cache => Path.Combine(Home, RenderScripts.RootFolder, RenderServer.Cache);

        public static async Task<ServeLab> StartAsync()
        {
            var r = new ServeLab();
            Directory.CreateDirectory(r.Home);
            Directory.CreateDirectory(Path.Combine(r.Project, "textures"));
            r.Lab = await Lab.StartAsync(desktop: c => new RenderDesktop(c.Send, r.Home, r.Processes));
            r.Session = r.Lab.Session(new Prompt(r.Lab.Host.AccessCode));
            r.Session.Start();
            await Wait.Until(() => r.Session.State == SessionState.Connected, "session établie");
            r.Client = new RenderServerClient(r.Session);
            return r;
        }

        public ServeJob Job(string scene, ServeFrames frames = ServeFrames.Animation, int? first = null, int? last = null, ServeDevice device = ServeDevice.Auto) =>
            new("essai é", scene, ServeManifest.Build(Project, null, null), frames, first, last, device);

        public async ValueTask DisposeAsync()
        {
            foreach (var p in Processes) { if (!p.HasExited && !p.WaitForExit(5000)) p.Kill(true); p.WaitForExit(); p.Dispose(); }
            await Lab.DisposeAsync();
            foreach (var f in Directory.EnumerateFiles(Dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); // cache en lecture seule
            Directory.Delete(Dir, true);
        }
    }

    [Fact]
    public async Task Seuls_les_fichiers_nouveaux_ou_modifies_voyagent()
    {
        await using var lab = await ServeLab.StartAsync();
        File.WriteAllBytes(Path.Combine(lab.Project, "scène.blend"), RandomNumberGenerator.GetBytes(50_000));
        File.WriteAllBytes(Path.Combine(lab.Project, "textures", "bois é.png"), RandomNumberGenerator.GetBytes(400_000));
        File.WriteAllBytes(Path.Combine(lab.Project, "textures", "copie.png"), File.ReadAllBytes(Path.Combine(lab.Project, "textures", "bois é.png")));

        var first = await lab.Session.ServeAsync(new(0, ServeOp.Submit, Submit: lab.Job("scène.blend")));
        if (Blender is null)
        {
            // Sans Blender, le PC refuse avant que le moindre fichier parte.
            Assert.Contains("Blender est introuvable", first.Error);
            return;
        }
        Assert.Null(first.Error);
        Assert.Equal(2, first.Missing!.Length); // deux textures identiques : un seul envoi
        var job = lab.Job("scène.blend");
        foreach (var f in job.Files.DistinctBy(f => f.Sha256)) await lab.Session.Files!.UploadAsync(Path.Combine(lab.Project, f.Path), $@"{first.Inbox}\{f.Sha256}", overwrite: true);
        Assert.Null((await lab.Session.ServeAsync(new(0, ServeOp.Start, first.Job))).Error);
        await lab.Client.StopAsync(first.Job!);

        // La scène change, les textures non : seule la scène repart.
        File.WriteAllBytes(Path.Combine(lab.Project, "scène.blend"), RandomNumberGenerator.GetBytes(50_000));
        var second = await lab.Session.ServeAsync(new(0, ServeOp.Submit, Submit: lab.Job("scène.blend")));
        Assert.Equal([lab.Job("scène.blend").Files.Single(f => f.Path == "scène.blend").Sha256], second.Missing!);
        Assert.NotEqual(first.Job, second.Job);
    }

    [Fact]
    public async Task Un_fichier_altere_ou_un_chemin_hors_du_projet_est_refuse()
    {
        if (Blender is null) { output.WriteLine("Blender absent : test sans objet."); return; }
        await using var lab = await ServeLab.StartAsync();
        File.WriteAllBytes(Path.Combine(lab.Project, "scène.blend"), RandomNumberGenerator.GetBytes(10_000));
        var job = lab.Job("scène.blend");
        var reply = await lab.Session.ServeAsync(new(0, ServeOp.Submit, Submit: job));
        File.WriteAllBytes(Path.Combine(lab.Dir, "faux"), RandomNumberGenerator.GetBytes(10_000));
        await lab.Session.Files!.UploadAsync(Path.Combine(lab.Dir, "faux"), $@"{reply.Inbox}\{reply.Missing![0]}", overwrite: true);
        var start = await lab.Session.ServeAsync(new(0, ServeOp.Start, reply.Job));
        Assert.Contains("altéré", start.Error);
        Assert.Empty(Directory.EnumerateFiles(lab.Cache));

        var escape = job with { Files = [.. job.Files, new(@"..\..\evade.txt", 1, new string('c', 64))] };
        Assert.Contains("Chemin refusé", (await lab.Session.ServeAsync(new(0, ServeOp.Submit, Submit: escape))).Error);
        Assert.Contains("inconnu", (await lab.Session.ServeAsync(new(0, ServeOp.Status, @"..\..\Windows"))).Error);
    }

    private async Task<string> SceneAsync(ServeLab lab, int frames, int size = 64, int samples = 1)
    {
        var scene = Path.Combine(lab.Project, "scène test.blend");
        var script = Path.Combine(lab.Dir, "scene.py");
        File.WriteAllText(script, $"""
            import bpy
            s = bpy.context.scene
            s.render.resolution_x = {size}
            s.render.resolution_y = {size * 3 / 4}
            s.frame_start = 1
            s.frame_end = {frames}
            s.frame_current = 3
            s.render.engine = 'CYCLES'
            s.cycles.samples = {samples}
            s.render.image_settings.file_format = 'PNG'
            bpy.ops.wm.save_as_mainfile(filepath=r'{scene}')
            """);
        using var p = Process.Start(new ProcessStartInfo(Blender!, ["-b", "--factory-startup", "-P", script]) { CreateNoWindow = true, UseShellExecute = false })!;
        await p.WaitForExitAsync();
        Assert.True(File.Exists(scene));
        File.WriteAllText(Path.Combine(lab.Project, "scène test.blend1"), "sauvegarde, jamais envoyée");
        return "scène test.blend";
    }

    private static async Task<(ServeState State, List<ServeProgress> Seen)> RenderAsync(ServeLab lab, ServeJob job, string local, Func<ServeProgress, bool>? stopWhen = null)
    {
        var seen = new List<ServeProgress>();
        var name = await lab.Client.SubmitAsync(job, lab.Project, p => { lock (seen) seen.Add(p); });
        var stopping = false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var state = await lab.Client.FollowAsync(name, local, p =>
        {
            lock (seen) seen.Add(p);
            if (!stopping && stopWhen?.Invoke(p) == true) { stopping = true; _ = lab.Client.StopAsync(name); }
        }, ct: timeout.Token);
        return (state, seen);
    }

    [Fact]
    public async Task Vrai_rendu_reparti_sur_les_cartes_et_images_rapatriees()
    {
        if (Blender is null) { output.WriteLine("Blender absent : test sans objet."); return; }
        await using var lab = await ServeLab.StartAsync();
        var scene = await SceneAsync(lab, 6);
        var local = Path.Combine(lab.Dir, "reçu");
        var (state, seen) = await RenderAsync(lab, lab.Job(scene), local);

        Assert.True(state.Phase == ServePhase.Done, $"{state.Message}\n{string.Join('\n', RenderDesktop.Output.TakeLast(30))}");
        Assert.Equal(6, state.Total);
        Assert.Equal(Enumerable.Range(1, 6).Select(i => $"image_{i:0000}.png"), Directory.GetFiles(local).Select(Path.GetFileName).Order());
        Assert.All(Directory.GetFiles(local), f => Assert.Equal("PNG", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(f), 1, 3)));
        Assert.Contains(seen, p => p.Stage == ServeStage.Rendering && p.LastFrame is not null);
        var job = Directory.GetDirectories(Path.Combine(lab.Home, RenderScripts.RootFolder, RenderServer.Folder)).Single();
        Assert.False(Directory.Exists(Path.Combine(job, "projet")), "le projet, fait de liens, est effacé à la fin");
        Assert.Single(Directory.GetFiles(lab.Cache)); // la scène seule : la sauvegarde .blend1 n'est pas partie
        output.WriteLine($"Calcul sur : {string.Join(", ", state.Devices ?? [])}");
        output.WriteLine(string.Join('\n', seen.Select(p => $"{p.Stage} {p.Message}").Distinct()));

        // Même scène, une image seule : rien n'est renvoyé, le cache suffit.
        var still = await RenderAsync(lab, lab.Job(scene, ServeFrames.Current, device: ServeDevice.Cpu), Path.Combine(lab.Dir, "image seule"));
        Assert.Equal(ServePhase.Done, still.State.Phase);
        Assert.Equal(["image_0003.png"], Directory.GetFiles(Path.Combine(lab.Dir, "image seule")).Select(f => Path.GetFileName(f)));
        Assert.Equal(["processeur"], still.State.Devices ?? []);
        Assert.DoesNotContain(still.Seen, p => p.Stage == ServeStage.Sending);
    }

    [Fact]
    public async Task Un_rendu_s_arrete_depuis_le_controleur()
    {
        if (Blender is null) { output.WriteLine("Blender absent : test sans objet."); return; }
        await using var lab = await ServeLab.StartAsync();
        var scene = await SceneAsync(lab, 400, size: 160, samples: 16);
        var local = Path.Combine(lab.Dir, "reçu");
        var (state, _) = await RenderAsync(lab, lab.Job(scene, ServeFrames.Range, 1, 400), local, p => p.LastFrame is not null);
        Assert.Equal(ServePhase.Stopped, state.Phase);
        var count = Directory.GetFiles(local).Length;
        Assert.InRange(count, 1, 399);
        Assert.All(Directory.GetFiles(local), f => Assert.True(new FileInfo(f).Length > 0));
        Assert.DoesNotContain(Process.GetProcessesByName("blender"), p => lab.Processes.Any(o => o.Id == p.Id));
        output.WriteLine($"Arrêté après {count} images : {state.Message}");
    }
}
