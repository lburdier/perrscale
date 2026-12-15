namespace PerrScale.Core.Security;

/// <summary>Droits accordés par la machine hôte à un appareil distant.</summary>
[Flags]
public enum SessionPermissions
{
    None = 0,
    ViewScreen = 1,
    ControlInput = 2,
    Clipboard = 4,
    FileRead = 8,
    FileWrite = 16,
    Power = 32,
    All = ViewScreen | ControlInput | Clipboard | FileRead | FileWrite | Power
}
