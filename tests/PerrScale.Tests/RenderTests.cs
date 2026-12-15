using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PerrScale.Client;
using PerrScale.Core.Files;
using PerrScale.Core.Protocol;
using PerrScale.Core.Rendering;
using PerrScale.Core.Security;
using PerrScale.Desktop;
using Xunit.Abstractions;

namespace PerrScale.Tests;

/// <summary>Imitation locale de SwissTransfer, d'après le code source public des applications d'Infomaniak. Aucun test ne contacte le vrai service.</summary>
public sealed class FakeSwissTransfer : IAsyncDisposable
{
    public const string Token = "jeton-de-test";
    private sealed class Transfer
    {
        public string Id = Guid.NewGuid().ToString(), File = Guid.NewGuid().ToString(), Name = "", Link = Guid.NewGuid().ToString(), Status = "pending";
        public string? Password;
        public long Size;
        public readonly SortedDictionary<int, byte[]> Chunks = [];
        public bool FileDone;
        public byte[] Content => [.. Chunks.Values.SelectMany(c => c)];
    }
    private readonly ConcurrentDictionary<string, Transfer> _transfers = new();
    private WebApplication _app = null!;
    private string _url = "";
    private int _failures;
    public string Api => _url + "/api/1";
    public bool TokenLeakedToStorage { get; private set; }
    public int CutDownloads { get; set; }
    public int FailedPuts { set => _failures = value; }
    public IEnumerable<string> Statuses => _transfers.Values.Select(t => t.Status);

    public static async Task<FakeSwissTransfer> StartAsync()
    {
        var f = new FakeSwissTransfer();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0").ConfigureKestrel(o => o.Limits.MaxRequestBodySize = null);
        f._app = builder.Build();
        f.Map();
        await f._app.StartAsync();
        f._url = f._app.Urls.First();
        return f;
    }

    private static IResult Ok(object? data) => Results.Json(new { result = "success", data });
    private static IResult Error(int status, string code) => Results.Json(new { result = "error", error = new { code } }, statusCode: status);

    private void Map()
    {
        _app.Use(async (c, next) =>
        {
            var authorized = c.Request.Headers.Authorization == "Bearer " + Token;
            if (c.Request.Path.StartsWithSegments("/stockage")) TokenLeakedToStorage |= c.Request.Headers.ContainsKey("Authorization");
            else if (!c.Request.Path.StartsWithSegments("/api/1/links") && !authorized) { await Error(401, "not_authorized").ExecuteAsync(c); return; }
            await next();
        });
        _app.MapGet("/api/1/users/me", () => Ok(new { id = 1, accounts = new[] { new { id = 4242 } } }));
        _app.MapPost("/api/1/accounts/4242/transfers", async (HttpRequest r) =>
        {
            var body = await r.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            var file = body.GetProperty("files")[0];
            var t = new Transfer { Name = file.GetProperty("path").GetString()!, Size = file.GetProperty("size").GetInt64(), Password = body.TryGetProperty("password", out var p) ? p.GetString() : null };
            if (body.GetProperty("language").GetString() != "fr" || body.GetProperty("recipients").GetArrayLength() != 0 || body.GetProperty("expires_in_days").GetInt32() is not (1 or 3 or 7 or 15 or 30)) return Error(422, "validation_failed");
            _transfers[t.Id] = t;
            return Ok(new { id = t.Id, files = new[] { new { id = t.File, path = t.Name, size = t.Size } } });
        });
        _app.MapPost("/api/1/transfers/{t}/files/{f}", (string t) => Ok(new { url = $"{_url}/stockage/{t}/1" }));
        _app.MapPost("/api/1/transfers/{t}/files/{f}/chunks/{i}", (string t, int i) => Ok(new { url = $"{_url}/stockage/{t}/{i}" }));
        _app.MapPut("/stockage/{t}/{i}", async (string t, int i, HttpContext c) =>
        {
            using var memory = new MemoryStream();
            await c.Request.Body.CopyToAsync(memory);
            if (Interlocked.Decrement(ref _failures) >= 0) return Results.StatusCode(503);
            _transfers[t].Chunks[i] = memory.ToArray();
            c.Response.Headers.ETag = $"\"{Convert.ToHexString(MD5.HashData(memory.ToArray()))}\"";
            return Results.Ok();
        });
        _app.MapPatch("/api/1/transfers/{t}/files/{f}", async (string t, HttpRequest r) =>
        {
            var transfer = _transfers[t];
            if (transfer.Chunks.Count > 1)
            {
                var etags = (await r.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("etags").EnumerateArray().ToArray();
                if (etags.Length != transfer.Chunks.Count || etags.Where((e, i) => e.GetProperty("chunk_index").GetInt32() != i + 1 || !e.GetProperty("etag").GetString()!.Contains(Convert.ToHexString(MD5.HashData(transfer.Chunks[i + 1])))).Any()) return Error(422, "bad_etags");
            }
            transfer.FileDone = transfer.Chunks.Values.Sum(c => (long)c.Length) == transfer.Size;
            return transfer.FileDone ? Ok(true) : Error(422, "incomplete");
        });
        _app.MapPatch("/api/1/accounts/4242/transfers/{t}", async (string t, HttpRequest r) =>
        {
            var transfer = _transfers[t];
            transfer.Status = (await r.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("status").GetString()!;
            return transfer.Status != "completed" || transfer.FileDone ? Ok(new { link = new { id = transfer.Link } }) : Error(422, "incomplete");
        });
        _app.MapGet("/api/1/links/{l}", (string l, HttpRequest r) => Find(l, r) is var (t, error) && t is null ? error! :
            Ok(new { id = l, transfer = new { id = t.Id, expires_at = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds(), files = new[] { new { id = t.File, path = t.Name, size = t.Size } } } }));
        _app.MapGet("/api/1/links/{l}/files/{f}", (string l, HttpRequest r) => Find(l, r) is var (t, error) && t is null ? error! : Ok(new { url = $"{_url}/stockage/{t.Id}" }));
        _app.MapGet("/stockage/{t}", async (string t, HttpContext c) =>
        {
            var content = _transfers[t].Content;
            if (CutDownloads > 0 && !c.Request.Headers.ContainsKey("Range"))
            {
                CutDownloads--;
                c.Response.ContentLength = content.Length;
                await c.Response.Body.WriteAsync(content.AsMemory(0, content.Length / 2));
                await c.Response.Body.FlushAsync();
                c.Abort();
                return;
            }
            await Results.Bytes(content, enableRangeProcessing: true).ExecuteAsync(c);
        });
    }

    private (Transfer? Transfer, IResult? Error) Find(string link, HttpRequest r)
    {
        var t = _transfers.Values.FirstOrDefault(t => t.Link == link && t.Status == "completed");
        if (t is null) return (null, Error(404, "object_not_found"));
        return t.Password is not null && r.Headers["Transfer-Password"] != t.Password ? (null, Error(403, "password_required")) : (t, null);
    }

    public byte[] Download(string link) => _transfers.Values.Single(t => link.EndsWith(t.Link)).Content;
    public ValueTask DisposeAsync() => _app.DisposeAsync();
}

/// <summary>Faux dossier personnel : les rendus de test n'apparaissent jamais dans celui de l'utilisateur.</summary>
internal sealed class SandboxFiles(string documents) : IFileAccess
{
    public T Run<T>(Func<T> action) => action();
    public IEnumerable<(string Label, string Path)> KnownFolders() => [(RenderScripts.RootPlace, documents)];
}

/// <summary>Bureau sans capture ni saisie : fichiers et scripts de rendu réels, dans un dossier temporaire, sans fenêtre.</summary>
internal sealed class RenderDesktop : IDesktopSession
{
    private readonly DesktopSession _inner;
    public RenderDesktop(SendMessage send, string documents, ConcurrentBag<Process> processes) => _inner = new DesktopSession(send, new DesktopSessionOptions
    {
        FileAccess = new SandboxFiles(documents),
        RunScript = (script, directory, environment) =>
        {
            var start = new ProcessStartInfo("cmd.exe", ScriptLaunch.CommandLine(script)) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var (name, value) in environment) start.Environment[name] = value;
            start.Environment["PERRSCALE_SANS_PAUSE"] = "1";
            var p = Process.Start(start)!;
            p.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (Output) Output.Add(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (Output) Output.Add("! " + e.Data); };
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            processes.Add(p);
        }
    });
    public static List<string> Output { get; } = [];
    public void Start() { }
    public ValueTask HandleAsync(MessageType type, ReadOnlyMemory<byte> body) => _inner.HandleAsync(type, body);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

[Collection("Rendu")]
public class RenderTests(ITestOutputHelper output)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    [Theory]
    [InlineData("https://www.swisstransfer.com/dl/4F2B6C1e-0000-4000-8000-0123456789ab", "4f2b6c1e-0000-4000-8000-0123456789ab")]
    [InlineData("  https://swisstransfer.com/d/4f2b6c1e-0000-4000-8000-0123456789ab?lang=fr ", "4f2b6c1e-0000-4000-8000-0123456789ab")]
    [InlineData("4f2b6c1e-0000-4000-8000-0123456789ab", "4f2b6c1e-0000-4000-8000-0123456789ab")]
    [InlineData("https://swisstransfer.com.exemple.fr/dl/4f2b6c1e-0000-4000-8000-0123456789ab", null)]
    [InlineData("http://www.swisstransfer.com/dl/4f2b6c1e-0000-4000-8000-0123456789ab", null)]
    [InlineData("", null)]
    public void Lien_SwissTransfer_reconnu(string text, string? expected) => Assert.Equal(expected, SwissTransferClient.ParseLink(text));

    [Theory]
    [InlineData(1000)]
    [InlineData(25 * 1024 * 1024 + 7)]
    public async Task Depot_puis_lecture_du_lien(int size)
    {
        await using var fake = await FakeSwissTransfer.StartAsync();
        fake.FailedPuts = 1; // une coupure en route doit être rattrapée
        var file = Path.GetTempFileName();
        try
        {
            var content = RandomNumberGenerator.GetBytes(size);
            await File.WriteAllBytesAsync(file, content);
            var client = new SwissTransferClient(Http, FakeSwissTransfer.Token, fake.Api);
            var account = await client.VerifyAsync();
            Assert.Equal(4242, account);
            var link = await client.UploadAsync(file, account, new("essai", Password: "secret"));
            Assert.Equal(content, fake.Download(link));
            Assert.False(fake.TokenLeakedToStorage);
            Assert.Equal(size, (await client.GetLinkAsync(link, "secret")).TotalSize);
            Assert.Contains("mot de passe", (await Assert.ThrowsAsync<SwissTransferException>(() => client.GetLinkAsync(link))).Message);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Jeton_refuse_message_clair()
    {
        await using var fake = await FakeSwissTransfer.StartAsync();
        Assert.Contains("refusé ou expiré", (await Assert.ThrowsAsync<SwissTransferException>(() => new SwissTransferClient(Http, "faux", fake.Api).VerifyAsync())).Message);
    }

    [Fact]
    public void Nom_de_dossier_sans_caractere_piegeux()
    {
        var date = new DateTime(2026, 1, 2, 3, 4, 5);
        Assert.Equal("Scene-ete-100-20260102-030405", RenderRunner.FolderName("Scène d'été 100%".Replace("d'", ""), date));
        Assert.Equal("rendu-20260102-030405", RenderRunner.FolderName("../..", date));
    }

    [Fact]
    public void Bat_sans_injection_possible_par_les_champs()
    {
        var settings = new RenderSettings { Name = "x\r\ndel *", Scene = "a\" & calc & \".blend", BlenderPath = "C:\\100%\\blender.exe", FirstFrame = 1, LastFrame = 5 };
        var bat = System.Text.Encoding.UTF8.GetString(RenderScripts.Build(settings, new("x", "", null, null, null, true, RenderTransfer.Direct, null, 7, null, 5)).Single(f => f.Path == "RENDU_PORTABLE.bat").Content);
        Assert.DoesNotContain("\r\ndel", bat);
        Assert.Contains("set \"SCENE=%PROJET%\\a & calc & .blend\"", bat);
        Assert.Contains("set \"BLENDER=C:\\100%%\\blender.exe\"", bat);
        Assert.Contains("-s 1 -e 5 -a", bat);
        Assert.Throws<ArgumentException>(() => RenderScripts.Build(settings with { CyclesDevice = "CPU & calc" }, null!).ToArray());
    }

    [Theory]
    [InlineData(SessionPermissions.ControlInput, false)]
    [InlineData(SessionPermissions.FileWrite, false)]
    [InlineData(SessionPermissions.ControlInput | SessionPermissions.FileWrite, true)]
    public void Lancer_un_script_exige_deux_droits(SessionPermissions granted, bool expected) =>
        Assert.Equal(expected, PermissionGate.AllowsIncoming(MessageType.RenderLaunch, Json.Write(new RenderLaunch("x", RenderStep.Fetch)), granted));

    [Theory]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"{docs}\PerrScale Rendu\..\Autre")]
    [InlineData(@"{docs}\PerrScale Rendu\a\b")]
    [InlineData("relatif")]
    public void Dossier_hors_du_mode_rendu_refuse(string folder)
    {
        var started = false;
        var docs = Path.GetTempPath().TrimEnd('\\');
        var options = new DesktopSessionOptions { FileAccess = new SandboxFiles(docs), RunScript = (_, _, _) => started = true };
        Assert.NotNull(ScriptLaunch.Run(new RenderLaunch(folder.Replace("{docs}", docs), RenderStep.Fetch), options));
        Assert.False(started);
    }

    // ---------------------------------------------------------------- de bout en bout

    private sealed class RenderLab : IAsyncDisposable
    {
        public Lab Lab = null!;
        public RemoteSession Session = null!;
        public FakeSwissTransfer Swiss = null!;
        public string Dir = Directory.CreateTempSubdirectory("perrscale rendu é").FullName; // accent et espace volontaires
        public readonly ConcurrentBag<Process> Processes = [];
        public string Documents => Path.Combine(Dir, "Documents");
        public string Project => Path.Combine(Dir, "projet source");

        public static async Task<RenderLab> StartAsync()
        {
            var r = new RenderLab();
            Directory.CreateDirectory(r.Documents);
            Directory.CreateDirectory(Path.Combine(r.Project, "textures"));
            File.WriteAllBytes(Path.Combine(r.Project, "textures", "bois é.bin"), RandomNumberGenerator.GetBytes(300_000));
            File.WriteAllText(Path.Combine(r.Project, "vieux.blend1"), "sauvegarde");
            r.Swiss = await FakeSwissTransfer.StartAsync();
            r.Lab = await Lab.StartAsync(desktop: c => new RenderDesktop(c.Send, r.Documents, r.Processes));
            r.Session = r.Lab.Session(new Prompt(r.Lab.Host.AccessCode));
            r.Session.Start();
            await Wait.Until(() => r.Session.State == SessionState.Connected, "session établie");
            return r;
        }

        public RenderRunner Runner(string? token = FakeSwissTransfer.Token) => new(Session, Http, token, Swiss.Api);

        public async Task<RenderStatus> WaitAsync(RenderRunner runner, string folder, Func<RenderStatus, bool> condition, int seconds = 60)
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            RenderStatus? last = null;
            while (DateTime.UtcNow < deadline)
            {
                if (await runner.ReadStatusAsync(folder) is { } s && condition(last = s)) return s;
                await Task.Delay(200);
            }
            throw new TimeoutException($"Dernier état : {last}\n{string.Join('\n', RenderDesktop.Output.TakeLast(40))}");
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var p in Processes) { if (!p.HasExited && !p.WaitForExit(5000)) p.Kill(true); p.WaitForExit(); p.Dispose(); }
            await Lab.DisposeAsync();
            await Swiss.DisposeAsync();
            Directory.Delete(Dir, true);
        }
    }

    private static Dictionary<string, byte[]> Unzip(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip));
        return archive.Entries.ToDictionary(e => e.FullName, e => { using var s = e.Open(); using var m = new MemoryStream(); s.CopyTo(m); return m.ToArray(); });
    }

    [Fact]
    public async Task Cycle_complet_par_SwissTransfer_avec_accord_et_coupure()
    {
        await using var lab = await RenderLab.StartAsync();
        File.WriteAllText(Path.Combine(lab.Project, "rendre.bat"), "@echo off\r\ncopy /b \"textures\\*.bin\" \"%SORTIE%\\image_0001.bin\" >nul\r\necho %PERRSCALE_SWISSTRANSFER%> \"%SORTIE%\\jeton.txt\"\r\n");
        lab.Swiss.CutDownloads = 1;
        var runner = lab.Runner();
        var reports = new ConcurrentQueue<RenderStatus>();
        var folder = await runner.StartAsync(new RenderSettings { Name = "Démo d'essai", Source = lab.Project, Tool = RenderTool.Command, Command = "rendre.bat" }, reports.Enqueue);
        Assert.Contains(reports, r => r.Message!.Contains("Dépôt du projet"));

        await lab.WaitAsync(runner, folder, s => s.Phase == RenderPhase.Ready);
        Assert.True(File.Exists(Path.Combine(folder, "projet", "textures", "bois é.bin")));
        Assert.False(File.Exists(Path.Combine(folder, "projet", "vieux.blend1")));
        await Task.Delay(800);
        Assert.Equal(RenderPhase.Ready, (await runner.ReadStatusAsync(folder))!.Phase); // rien ne démarre sans accord

        await runner.StartRenderAsync(folder);
        var done = await lab.WaitAsync(runner, folder, s => s.Finished);
        Assert.True(done.Phase == RenderPhase.Done, $"{done.Message}\n{string.Join((char)10, RenderDesktop.Output.TakeLast(30))}");
        Assert.NotNull(SwissTransferClient.ParseLink(done.Link));
        var result = Unzip(lab.Swiss.Download(done.Link!));
        Assert.Equal(File.ReadAllBytes(Path.Combine(lab.Project, "textures", "bois é.bin")), result["image_0001.bin"]);
        // Le jeton ne doit être visible ni du programme de rendu, ni sur le disque, ni du stockage.
        Assert.DoesNotContain(FakeSwissTransfer.Token, System.Text.Encoding.UTF8.GetString(result["jeton.txt"]));
        Assert.DoesNotContain(Directory.EnumerateFiles(lab.Documents, "*", SearchOption.AllDirectories), f => File.ReadAllText(f).Contains(FakeSwissTransfer.Token));
        Assert.False(lab.Swiss.TokenLeakedToStorage);
        Assert.Contains(lab.Lab.Audit.ReadAll(), e => e.Event == "Script de rendu lancé");
        Assert.DoesNotContain(lab.Lab.Audit.ReadAll(), e => e.Detail?.Contains(FakeSwissTransfer.Token) == true);
    }

    [Fact]
    public async Task Sans_jeton_tout_passe_par_la_connexion_directe()
    {
        await using var lab = await RenderLab.StartAsync();
        var runner = lab.Runner(null);
        var folder = await runner.StartAsync(new RenderSettings { Name = "direct", Source = lab.Project, ProjectTransfer = RenderTransfer.Direct, ResultTransfer = RenderTransfer.Direct, Tool = RenderTool.Command, Command = "copy textures\\*.bin \"%SORTIE%\"", AutoStart = true }, _ => { });
        var done = await lab.WaitAsync(runner, folder, s => s.Finished);
        Assert.True(done.Phase == RenderPhase.Done, $"{done.Message}\n{string.Join((char)10, RenderDesktop.Output.TakeLast(30))}");
        Assert.Null(done.Link);
        var local = Path.Combine(lab.Dir, "resultat.zip");
        await runner.FetchResultAsync(done, local, null);
        Assert.Equal(done.ResultSha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(local))));
        Assert.Contains("bois é.bin", Unzip(File.ReadAllBytes(local)).Keys);
    }

    [Fact]
    public async Task Annulation_arrete_le_programme_de_rendu()
    {
        await using var lab = await RenderLab.StartAsync();
        var runner = lab.Runner(null);
        // « waitfor » d'un signal qui n'existe pas : un programme long, propre à ce test.
        var folder = await runner.StartAsync(new RenderSettings { Name = "long", Source = lab.Project, ProjectTransfer = RenderTransfer.Direct, ResultTransfer = RenderTransfer.Direct, Tool = RenderTool.Command, Command = "waitfor /t 300 PerrScaleJamais", AutoStart = true }, _ => { });
        await lab.WaitAsync(runner, folder, s => s.Phase == RenderPhase.Render);
        await runner.CancelAsync(folder);
        Assert.Equal(RenderPhase.Canceled, (await lab.WaitAsync(runner, folder, s => s.Finished)).Phase);
        await Wait.Until(() => Process.GetProcessesByName("waitfor").Length == 0, "programme arrêté");
    }

    [Fact]
    public async Task Echec_du_rendu_signale_puis_depot_relance()
    {
        await using var lab = await RenderLab.StartAsync();
        var runner = lab.Runner();
        var folder = await runner.StartAsync(new RenderSettings { Name = "echec", Source = lab.Project, ProjectTransfer = RenderTransfer.Direct, Tool = RenderTool.Command, Command = "cmd /c exit 7", AutoStart = true }, _ => { });
        var failed = await lab.WaitAsync(runner, folder, s => s.Finished);
        Assert.Equal(RenderPhase.Failed, failed.Phase);
        Assert.Contains("code 7", failed.Message);
        await Wait.Until(() => lab.Processes.All(p => p.HasExited), "script terminé");
        File.WriteAllText(Path.Combine(folder, "rendu", "image.txt"), "ok");
        await runner.LaunchAsync(folder, RenderStep.Deposit);
        Assert.NotNull((await lab.WaitAsync(runner, folder, s => s.Phase == RenderPhase.Done)).Link);
    }

    [Fact]
    public async Task Projet_altere_sur_le_service_tiers_refuse()
    {
        await using var lab = await RenderLab.StartAsync();
        var settings = new RenderSettings { Name = "altere", Source = lab.Project, Tool = RenderTool.Command, Command = "echo x", AutoStart = true };
        var runner = lab.Runner();
        var folder = Path.Combine(lab.Documents, RenderScripts.RootFolder, "altere");
        Directory.CreateDirectory(Path.Combine(folder, "scripts"));
        Directory.CreateDirectory(Path.Combine(folder, "reception"));
        File.WriteAllText(Path.Combine(folder, "reception", "projet.zip"), "pas le bon contenu");
        foreach (var (path, content) in RenderScripts.Build(settings, new("altere", lab.Swiss.Api, null, null, new string('0', 64), true, RenderTransfer.Direct, null, 7, null, 0))) File.WriteAllBytes(Path.Combine(folder, path), content);
        await runner.LaunchAsync(folder, RenderStep.Fetch);
        Assert.Contains("altéré", (await lab.WaitAsync(runner, folder, s => s.Finished)).Message);
        Assert.False(Directory.Exists(Path.Combine(folder, "projet")));
    }

    /// <summary>Vrai rendu avec Blender s'il est installé sur la machine de test.</summary>
    [Fact]
    public async Task Vrai_rendu_Blender_de_deux_images()
    {
        var blender = Directory.Exists(@"C:\Program Files\Blender Foundation") ? Directory.GetFiles(@"C:\Program Files\Blender Foundation", "blender.exe", SearchOption.AllDirectories).Order().LastOrDefault() : null;
        if (blender is null) { output.WriteLine("Blender absent : test sans objet."); return; }
        await using var lab = await RenderLab.StartAsync();
        var scene = Path.Combine(lab.Project, "scène test.blend");
        var script = Path.Combine(lab.Dir, "scene.py");
        File.WriteAllText(script, $"import bpy\ns=bpy.context.scene\ns.render.resolution_x=64\ns.render.resolution_y=48\ns.frame_start=1\ns.frame_end=9\ns.render.engine='CYCLES'\ns.cycles.samples=1\nbpy.ops.wm.save_as_mainfile(filepath=r'{scene}')\n");
        using (var p = Process.Start(new ProcessStartInfo(blender, ["-b", "--factory-startup", "-P", script]) { CreateNoWindow = true, UseShellExecute = false })!) await p.WaitForExitAsync();
        Assert.True(File.Exists(scene));

        var runner = lab.Runner();
        var folder = await runner.StartAsync(new RenderSettings { Name = "blender", Source = lab.Project, Scene = "scène test.blend", FirstFrame = 1, LastFrame = 2, Format = "PNG", CyclesDevice = "CPU", AutoStart = true }, _ => { });
        var done = await lab.WaitAsync(runner, folder, s => s.Finished, 240);
        Assert.True(done.Phase == RenderPhase.Done, done.Message);
        var images = Unzip(lab.Swiss.Download(done.Link!));
        Assert.Equal(["image_0001.png", "image_0002.png"], images.Keys.Order());
        Assert.All(images.Values, i => Assert.Equal("PNG", System.Text.Encoding.ASCII.GetString(i, 1, 3)));
        output.WriteLine($"Rendu par {blender} : {string.Join(", ", images.Select(i => $"{i.Key} {i.Value.Length} o"))}");
    }
}
