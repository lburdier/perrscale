namespace PerrScale.Desktop;

/// <summary>
/// Windows affiche l'écran de connexion et les demandes UAC sur un bureau séparé et protégé.
/// Seul un processus SYSTEM (mode service) peut l'ouvrir ; en mode portable l'ouverture est refusée, et c'est voulu.
/// </summary>
internal sealed class InputDesktop : IDisposable
{
    private nint _handle;
    private InputDesktop(nint handle, string name) => (_handle, Name) = (handle, name);

    public string Name { get; }
    /// <summary>Bureau de l'écran de verrouillage PerrScale : créé par cette session, il reste ouvert au mode portable.</summary>
    public bool IsShield => ScreenShield.IsShieldDesktop(Name);
    public bool IsSecure => !IsShield && !Name.Equals("Default", StringComparison.OrdinalIgnoreCase);

    public static InputDesktop? Open()
    {
        var handle = Native.OpenInputDesktop(0, false, Native.DESKTOP_ACCESS);
        if (handle == 0) handle = ScreenShield.OpenHeld();
        return handle == 0 ? null : new InputDesktop(handle, NameOf(handle));
    }

    /// <summary>Rattache le fil d'exécution courant à ce bureau (le fil ne doit posséder aucune fenêtre).</summary>
    public bool Attach() => Native.SetThreadDesktop(_handle);

    private static unsafe string NameOf(nint handle)
    {
        const int UoiName = 2;
        var buffer = stackalloc char[64];
        return Native.GetUserObjectInformationW(handle, UoiName, buffer, 128, out _) ? new string(buffer) : "";
    }

    public void Dispose()
    {
        // Sans effet si un fil y est encore attaché : Windows le libère alors à la fin du fil.
        if (_handle != 0) Native.CloseDesktop(_handle);
        _handle = 0;
    }
}
