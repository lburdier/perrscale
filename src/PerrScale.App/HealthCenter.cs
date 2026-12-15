using System.IO;
using System.Security.Cryptography;
using System.Windows;
using PerrScale.App.Windows;
using PerrScale.Client;
using PerrScale.Core;
using PerrScale.Core.Monitoring;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;
using PerrScale.Desktop;

namespace PerrScale.App;

/// <summary>Derniers relevés de cet ordinateur et des ordinateurs contrôlés. Conservés, pour rester lisibles quand ils sont éteints.</summary>
public sealed class HealthCenter
{
    private readonly string _path;
    private readonly DpapiProtector _protector = new(false);
    private readonly Dictionary<string, HealthReport> _reports = [];
    private DateTime _saved;
    private bool _reading;

    public HealthCenter(AppPaths paths)
    {
        _path = Path.Combine(paths.Directory, "surveillance.bin");
        try { if (File.Exists(_path)) _reports = Json.Read<Dictionary<string, HealthReport>>(_protector.Unprotect(File.ReadAllBytes(_path))); }
        catch (Exception e) when (e is CryptographicException or InvalidDataException or IOException) { /* relevés perdus : ils se reconstituent à la prochaine connexion */ }
    }

    public HealthReport? Local { get; private set; }
    public HealthReport? Of(string id) => _reports.GetValueOrDefault(id);
    public event Action? Changed;

    /// <summary>Branché sur chaque session : un relevé est demandé dès la connexion.</summary>
    public void Watch(RemoteSession session)
    {
        session.HealthReceived += r => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            _reports[session.TargetId] = r;
            if (DateTime.UtcNow - _saved > TimeSpan.FromMinutes(1))
            {
                _saved = DateTime.UtcNow;
                try { AtomicFile.WriteAllBytes(_path, _protector.Protect(Json.Write(_reports))); } catch (IOException) { }
            }
            Changed?.Invoke();
        });
        session.Authenticated += (_, _) => _ = session.RequestHealthAsync();
    }

    public async void Refresh()
    {
        foreach (var v in Application.Current.Windows.OfType<ViewerWindow>()) if (v.Session.State == SessionState.Connected) _ = v.Session.RequestHealthAsync();
        if (_reading) return;
        _reading = true;
        try { Local = await Task.Run(() => HealthProbe.ReadAsync()); Changed?.Invoke(); }
        finally { _reading = false; }
    }

    public void Forget(string id) => _reports.Remove(id);
}
