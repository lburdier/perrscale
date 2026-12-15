using System.Text;
using PerrScale.Core.Protocol;
using PerrScale.Desktop;
using Xunit.Abstractions;

namespace PerrScale.Tests;

public class ScreenTests(ITestOutputHelper output)
{
    private static ScreenInfo Screens(params string?[] labels) =>
        new([.. labels.Select((l, i) => new MonitorInfo(i, $@"\\.\DISPLAY{i + 1}", i * 1920, 0, 1920, 1080, i == 0) { Label = l })], 0);

    [Fact]
    public void Titres_des_ecrans()
    {
        Assert.Equal(["EK240Y", "Artist22R Pro", "ASUS VN247"], Screens("EK240Y", "Artist22R Pro", "ASUS VN247").Titles());
        Assert.Equal(["DELL (1)", "écran 2", "DELL (2)"], Screens("DELL", null, "DELL").Titles());
        Assert.Equal(["écran 1", "écran 2"], Screens("", " \n ").Titles());
    }

    [Fact]
    public void Nom_recu_ramene_a_une_ligne_courte()
    {
        var title = Screens("A\r\nB" + new string('x', 5000)).Titles()[0];
        Assert.StartsWith("ABx", title);
        Assert.Equal(40, title.Length);
    }

    [Fact]
    public void Hote_plus_ancien_sans_noms_accepte()
    {
        var old = """{"monitors":[{"id":0,"name":"\\\\.\\DISPLAY1","x":0,"y":0,"width":1920,"height":1080,"primary":true}],"current":0}""";
        Assert.Equal(["écran 1"], Json.Read<ScreenInfo>(Encoding.UTF8.GetBytes(old)).Titles());
    }

    [Fact]
    public void Noms_transmis() => Assert.Equal("EK240Y", Json.Read<ScreenInfo>(Json.Write(Screens("EK240Y"))).Monitors[0].Label);

    [Fact, Trait("Category", "Bureau")]
    public void Noms_lus_dans_Windows()
    {
        var monitors = Monitors.Enumerate();
        var named = Monitors.WithLabels(monitors);
        Assert.Equal(monitors, named.Select(m => m with { Label = null })); // rien d'autre ne change
        output.WriteLine(string.Join(", ", new ScreenInfo(named, 0).Titles()));
        Assert.Contains(named, m => !string.IsNullOrEmpty(m.Label));
    }
}
