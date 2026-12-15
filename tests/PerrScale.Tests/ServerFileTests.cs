using System.Text;
using PerrScale.Core.Signaling;

namespace PerrScale.Tests;

public class ServerFileTests
{
    private static ServerFile Read(string text, Encoding? encoding = null)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        File.WriteAllText(path, text, encoding ?? new UTF8Encoding(false));
        try { return ServerFile.Read(path); } finally { File.Delete(path); }
    }

    [Fact]
    public void Adresse_et_cle_lues()
    {
        Assert.Equal(new ServerFile("https://perrscale.exemple.fr", "clé"), Read("""{ "serverUrl": " https://perrscale.exemple.fr ", "accessKey": "clé" }"""));
        Assert.Null(Read("""{ "serverUrl": "http://192.168.1.10:5080" }""").AccessKey);
        Assert.Null(Read("""{ "serverUrl": "http://192.168.1.10:5080", "accessKey": "  " }""").AccessKey);
    }

    [Fact]
    public void Autres_reglages_ignores() =>
        Assert.Equal(new ServerFile("exemple.fr", null), Read("""{ "serverUrl": "exemple.fr", "acceptConnections": false, "swissTransferToken": "x" }"""));

    [Fact]
    public void Encodages_du_bloc_notes_et_de_powershell_acceptes()
    {
        foreach (var encoding in new Encoding[] { new UTF8Encoding(true), Encoding.Unicode, Encoding.BigEndianUnicode })
            Assert.Equal("clé", Read("""{ "serverUrl": "exemple.fr", "accessKey": "clé" }""", encoding).AccessKey);
    }

    [Theory]
    [InlineData("")]
    [InlineData("bonjour")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{ "serverUrl": 12 }""")]
    [InlineData("""{ "serverUrl": "" }""")]
    [InlineData("""{ "serverUrl": "ftp://exemple.fr" }""")]
    [InlineData("""{ "accessKey": "clé" }""")]
    public void Fichier_inutilisable_refuse(string text) => Assert.Throws<InvalidDataException>(() => Read(text));

    [Fact]
    public void Fichier_trop_gros_refuse() => Assert.Throws<InvalidDataException>(() => Read("{ \"serverUrl\": \"exemple.fr\" }" + new string(' ', 70_000)));
}
