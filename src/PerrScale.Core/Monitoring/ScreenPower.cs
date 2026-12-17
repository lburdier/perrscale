namespace PerrScale.Core.Monitoring;

public enum ScreenState
{
    /// <summary>Ce moniteur ne communique pas son état (dalle de portable, téléviseur, adaptateur…).</summary>
    Unknown,
    On,
    /// <summary>Sous tension mais noir : mis en veille par Windows, ou faute de signal.</summary>
    Standby,
    Off,
    /// <summary>Il répondait et ne répond plus : le plus souvent, éteint avec son bouton ou débranché du secteur.</summary>
    Silent
}

/// <param name="Name">Nom Windows de l'écran, le même que dans <see cref="Protocol.MonitorInfo"/>.</param>
public sealed record ScreenPower(string Name, ScreenState State);
public sealed record ScreenPowerReport(ScreenPower[] Screens);

/// <summary>Déduit l'état d'un moniteur de ses réponses successives. Une seule absence de réponse ne compte pas : elles sont courantes.</summary>
public sealed class ScreenPowerTracker
{
    private const int Misses = 2;
    private readonly Dictionary<string, (ScreenState Last, int Missed)> _known = [];

    /// <param name="key">Désigne le moniteur, modèle compris : un autre branché à sa place repart de zéro.</param>
    /// <param name="mode">Sa réponse (norme VESA MCCS, code D6), ou null s'il n'a pas répondu.</param>
    /// <param name="windowsOff">Windows a coupé l'affichage : tous les moniteurs sont noirs, quoi qu'ils répondent.</param>
    public ScreenState Read(string key, uint? mode, bool windowsOff)
    {
        ScreenState? answer = (mode & 0xFF) switch { 1 => ScreenState.On, 2 or 3 => ScreenState.Standby, 4 or 5 => ScreenState.Off, _ => null };
        if (windowsOff) return answer is ScreenState.Off ? ScreenState.Off : ScreenState.Standby; // sans en tirer de conclusion : en veille, beaucoup se taisent
        if (answer is { } state) { _known[key] = (state, 0); return state; }
        if (!_known.TryGetValue(key, out var known)) return ScreenState.Unknown; // n'a jamais répondu
        var missed = known.Missed + 1;
        _known[key] = (known.Last, missed);
        return missed < Misses || known.Last == ScreenState.Off ? known.Last : ScreenState.Silent;
    }
}

public static class ScreenPowerFormat
{
    public static string State(ScreenState state) => state switch
    {
        ScreenState.On => "allumé", ScreenState.Standby => "en veille", ScreenState.Off => "éteint", ScreenState.Silent => "probablement éteint", _ => "état inconnu"
    };

    public static bool IsDark(ScreenState state) => state is ScreenState.Standby or ScreenState.Off or ScreenState.Silent;

    /// <summary>« écran allumé », « écrans allumés », « écrans : 1 allumé, 2 éteints ».</summary>
    public static string Summary(IReadOnlyCollection<ScreenState> states)
    {
        if (states.Count == 1) return states.First() is ScreenState.Unknown ? "écran : état inconnu" : "écran " + State(states.First());
        var groups = states.GroupBy(s => s).OrderBy(g => g.Key is ScreenState.Unknown ? int.MaxValue : (int)g.Key).ToArray();
        if (groups is [var all]) return all.Key is ScreenState.Unknown ? "écrans : état inconnu" : "écrans " + Plural(all.Key, states.Count);
        return "écrans : " + string.Join(", ", groups.Select(g => $"{g.Count()} {(g.Key is ScreenState.Unknown ? "inconnu" + (g.Count() > 1 ? "s" : "") : Plural(g.Key, g.Count()))}"));
    }

    private static string Plural(ScreenState state, int count) => State(state) + (count > 1 && state is not ScreenState.Standby ? "s" : "");
}
