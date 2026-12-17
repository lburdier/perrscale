using System.ComponentModel;
using System.Diagnostics;
using PerrScale.Service;

namespace PerrScale.App;

public enum UnlockState { Off, Asking, On, Refused, Failed }

/// <summary>Déverrouillage sans service installé : demande l'accord de Windows, puis suit l'aide temporaire tant que PerrScale est ouvert.</summary>
public sealed class UnlockCenter : IAsyncDisposable
{
    private readonly AppCore _core;
    private readonly LockScreenLink _link = new();

    public UnlockCenter(AppCore core)
    {
        _core = core;
        _link.Changed += () => _core.OnUi(() =>
        {
            if (_link.Active) Set(UnlockState.On);
            else if (State == UnlockState.On) Set(UnlockState.Failed);
        });
    }

    public UnlockState State { get; private set; }
    public LockScreenLink Link => _link;

    public string Message => State switch
    {
        UnlockState.On => "Actif tant que PerrScale est ouvert : si cet ordinateur se verrouille, vous pourrez le déverrouiller à distance avec votre mot de passe Windows.",
        UnlockState.Asking => "Répondez « Oui » à la demande de Windows…",
        UnlockState.Refused => "Windows n'a pas reçu votre accord : cet ordinateur ne pourra pas être déverrouillé à distance.",
        UnlockState.Failed => "Le déverrouillage à distance s'est arrêté ou n'a pas pu démarrer.",
        _ => "Si cet ordinateur se verrouille, vous ne pourrez plus le contrôler. Activez le déverrouillage pour l'éviter : rien n'est installé, mais Windows demande votre accord à chaque ouverture de PerrScale."
    };

    private void Set(UnlockState state)
    {
        if (State == state) return;
        if (state == UnlockState.On) _core.Audit.Write("Déverrouillage à distance activé", detail: "aide temporaire");
        else if (State == UnlockState.On) _core.Audit.Write("Déverrouillage à distance arrêté", detail: "aide temporaire");
        State = state;
        _core.Notify();
    }

    /// <summary>Affiche la demande d'autorisation de Windows (UAC). Seule la personne devant l'écran peut y répondre.</summary>
    public async void Enable()
    {
        if (State is UnlockState.Asking or UnlockState.On) return;
        Set(UnlockState.Asking);
        var pipe = _link.Open();
        try
        {
            using var setup = await Task.Run(() => // l'appel attend la réponse : pas sur le fil de l'interface
            {
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
                foreach (var a in new[] { LockScreenHelper.SetupArgument, pipe, Environment.ProcessId.ToString() }) start.ArgumentList.Add(a);
                return Process.Start(start)!;
            });
            for (var i = 0; i < 240 && State == UnlockState.Asking && !setup.HasExited; i++) await Task.Delay(250);
            if (State == UnlockState.Asking) { _link.Close(); Set(UnlockState.Failed); }
        }
        catch (Win32Exception) { _link.Close(); if (State == UnlockState.Asking) Set(UnlockState.Refused); }
    }

    public void Disable() { Set(UnlockState.Off); _link.Close(); }

    public ValueTask DisposeAsync() => _link.DisposeAsync();
}
