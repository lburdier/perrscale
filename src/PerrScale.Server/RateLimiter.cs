namespace PerrScale.Server;

/// <summary>Compteur par fenêtre fixe d'une minute.</summary>
public sealed class RateLimiter(int perMinute)
{
    private readonly Dictionary<string, int> _counts = [];
    private long _window;

    public bool Allow(string key)
    {
        lock (_counts)
        {
            var window = Environment.TickCount64 / 60_000;
            if (window != _window) { _window = window; _counts.Clear(); }
            var count = _counts.GetValueOrDefault(key) + 1;
            _counts[key] = count;
            return count <= perMinute;
        }
    }
}
