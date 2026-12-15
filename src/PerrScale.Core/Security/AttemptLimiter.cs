namespace PerrScale.Core.Security;

/// <summary>Freine les essais de mot de passe : délai exponentiel par appareil, plus un plafond global.</summary>
public sealed class AttemptLimiter(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, (int Failures, DateTimeOffset BlockedUntil)> _entries = [];
    private readonly Queue<DateTimeOffset> _recentFailures = new();
    private const int FreeAttempts = 5;
    private const int GlobalFailuresPerTenMinutes = 60;

    public TimeSpan RetryAfter(string key)
    {
        lock (_entries)
        {
            var now = _clock.GetUtcNow();
            Trim(now);
            if (_recentFailures.Count >= GlobalFailuresPerTenMinutes) return _recentFailures.Peek().AddMinutes(10) - now;
            return _entries.TryGetValue(key, out var e) && e.BlockedUntil > now ? e.BlockedUntil - now : TimeSpan.Zero;
        }
    }

    public void Failed(string key)
    {
        lock (_entries)
        {
            var now = _clock.GetUtcNow();
            _recentFailures.Enqueue(now);
            var failures = _entries.TryGetValue(key, out var e) ? e.Failures + 1 : 1;
            var delay = failures < FreeAttempts ? 0 : Math.Min(3600, 30 * Math.Pow(2, Math.Min(10, failures - FreeAttempts)));
            _entries[key] = (failures, now.AddSeconds(delay));
            if (_entries.Count > 10_000) _entries.Remove(_entries.MinBy(p => p.Value.BlockedUntil).Key);
        }
    }

    public void Succeeded(string key) { lock (_entries) _entries.Remove(key); }

    private void Trim(DateTimeOffset now)
    {
        while (_recentFailures.Count > 0 && _recentFailures.Peek() < now.AddMinutes(-10)) _recentFailures.Dequeue();
    }
}
