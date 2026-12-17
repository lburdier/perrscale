using PerrScale.Core.Security;

namespace PerrScale.Core.Protocol;

/// <summary>
/// Point de contrôle unique des droits, appliqué côté hôte à chaque message reçu du contrôleur.
/// Tout type de message non listé est refusé.
/// </summary>
public static class PermissionGate
{
    public static bool AllowsIncoming(MessageType type, ReadOnlySpan<byte> body, SessionPermissions granted) => type switch
    {
        MessageType.ViewSettings or MessageType.FrameAck or MessageType.HealthRequest or MessageType.PerfRequest or MessageType.ActivityRequest or MessageType.ScreenPowerRequest => granted.HasFlag(SessionPermissions.ViewScreen),
        MessageType.Mouse or MessageType.Key or MessageType.ReleaseKeys or MessageType.TypeText or MessageType.Unlock or MessageType.Shield or MessageType.ShieldWatch or MessageType.ScreenPowerSet => granted.HasFlag(SessionPermissions.ControlInput),
        MessageType.Clipboard => granted.HasFlag(SessionPermissions.Clipboard),
        MessageType.PowerRequest => Json.Read<PowerRequest>(body).Action == PowerAction.SecureAttention
            ? granted.HasFlag(SessionPermissions.ControlInput)
            : granted.HasFlag(SessionPermissions.Power),
        MessageType.FileRequest => granted.HasFlag(Required(Json.Read<FileRequest>(body).Op)),
        MessageType.FileChunk => granted.HasFlag(SessionPermissions.FileWrite),
        MessageType.FileAck => granted.HasFlag(SessionPermissions.FileRead),
        // Exécuter un script revient à écrire un fichier puis à double-cliquer dessus : il faut les deux droits.
        MessageType.RenderLaunch => granted.HasFlag(SessionPermissions.ControlInput | SessionPermissions.FileWrite),
        // Le serveur de rendu reçoit des fichiers, lance Blender et renvoie des images : les trois droits.
        MessageType.RenderServe => granted.HasFlag(SessionPermissions.ControlInput | SessionPermissions.FileWrite | SessionPermissions.FileRead),
        _ => false
    };

    public static bool AllowsOutgoing(MessageType type, SessionPermissions granted) => type switch
    {
        MessageType.VideoFrame or MessageType.CursorShape or MessageType.CursorPosition or MessageType.ScreenInfo => granted.HasFlag(SessionPermissions.ViewScreen),
        MessageType.Clipboard => granted.HasFlag(SessionPermissions.Clipboard),
        _ => true
    };

    private static SessionPermissions Required(FileOp op) => op switch
    {
        FileOp.List or FileOp.Download => SessionPermissions.FileRead,
        FileOp.Cancel => SessionPermissions.None,
        _ => SessionPermissions.FileWrite
    };
}
