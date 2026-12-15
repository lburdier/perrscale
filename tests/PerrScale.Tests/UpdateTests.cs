using System.Net;
using System.Security.Cryptography;
using PerrScale.Core.Protocol;
using PerrScale.Core.Updates;

namespace PerrScale.Tests;

public class UpdateTests
{
    /// <summary>Imite les adresses de téléchargement des versions GitHub.</summary>
    private sealed class Releases : HttpMessageHandler
    {
        public readonly Dictionary<string, byte[]> Files = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(Files.TryGetValue(request.RequestUri!.AbsolutePath, out var f) ? new HttpResponseMessage { Content = new ByteArrayContent(f) } : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static readonly (string Pem, string Public) Key = UpdateSigning.CreateKey();
    private static readonly byte[] Program = RandomNumberGenerator.GetBytes(300_000);

    private static (UpdateClient Client, Releases Files) Publish(string version, string? pem = null, byte[]? served = null)
    {
        var files = new Releases();
        var manifest = Json.Write(new UpdateManifest(version, UpdateManifest.ExecutableName, Program.Length, Convert.ToHexString(SHA256.HashData(Program)), "Nouveautés", DateTimeOffset.UtcNow));
        files.Files["/moi/app/releases/latest/download/mise-a-jour.json"] = manifest;
        files.Files["/moi/app/releases/latest/download/mise-a-jour.sig"] = UpdateSigning.Sign(manifest, pem ?? Key.Pem);
        files.Files[$"/moi/app/releases/download/v{version}/PerrScale.exe"] = served ?? Program;
        return (new UpdateClient(new HttpClient(files), "moi/app", Key.Public), files);
    }

    [Fact]
    public async Task Version_plus_recente_et_signee_telechargee()
    {
        var (client, _) = Publish("1.2.0");
        var update = await client.CheckAsync(new Version(1, 1, 9));
        Assert.Equal("1.2.0", update!.Version);
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe");
        try { await client.DownloadAsync(update, file, null); Assert.Equal(Program, File.ReadAllBytes(file)); } finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("1.2.0")]
    [InlineData("1.1.0")]
    [InlineData("pas une version")]
    public async Task Version_identique_ou_ancienne_ignoree(string version) => Assert.Null(await Publish(version).Client.CheckAsync(new Version(1, 2, 0)));

    [Fact]
    public async Task Aucune_version_publiee() => Assert.Null(await new UpdateClient(new HttpClient(new Releases()), "moi/app", Key.Public).CheckAsync(new Version(1, 0, 0)));

    [Fact]
    public async Task Signature_d_une_autre_cle_ou_texte_modifie_refuses()
    {
        await Assert.ThrowsAsync<UpdateException>(() => Publish("9.0.0", UpdateSigning.CreateKey().PrivatePem).Client.CheckAsync(new Version(1, 0, 0)));
        var (client, files) = Publish("9.0.0");
        files.Files["/moi/app/releases/latest/download/mise-a-jour.json"][5] ^= 1;
        await Assert.ThrowsAsync<UpdateException>(() => client.CheckAsync(new Version(1, 0, 0)));
        var (unsigned, others) = Publish("9.0.0");
        others.Files.Remove("/moi/app/releases/latest/download/mise-a-jour.sig");
        await Assert.ThrowsAsync<UpdateException>(() => unsigned.CheckAsync(new Version(1, 0, 0)));
    }

    [Fact]
    public async Task Executable_substitue_refuse_et_efface()
    {
        var fake = (byte[])Program.Clone();
        fake[1000] ^= 1;
        var (client, _) = Publish("2.0.0", served: fake);
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe");
        var update = await client.CheckAsync(new Version(1, 0, 0));
        await Assert.ThrowsAsync<UpdateException>(() => client.DownloadAsync(update!, file, null));
        Assert.False(File.Exists(file));
        Assert.False(File.Exists(file + ".part"));
    }

    [Fact]
    public void Remplacement_d_un_programme_en_cours_d_execution()
    {
        var dir = Directory.CreateTempSubdirectory("perrscale-maj").FullName;
        var exe = Path.Combine(dir, "programme.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "waitfor.exe"), exe);
        File.WriteAllText(exe + ".nouveau", "nouvelle version");
        using var running = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "/t 60 PerrScaleMajJamais") { CreateNoWindow = true, UseShellExecute = false })!;
        try
        {
            SelfReplace.Swap(exe, exe + ".nouveau");
            Assert.Equal("nouvelle version", File.ReadAllText(exe));
        }
        finally { running.Kill(); running.WaitForExit(); }
        SelfReplace.Clean(exe);
        Assert.Equal([exe], Directory.GetFiles(dir));
        Directory.Delete(dir, true);
    }
}
