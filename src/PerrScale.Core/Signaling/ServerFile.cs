using System.Text;
using PerrScale.Core.Protocol;

namespace PerrScale.Core.Signaling;

/// <summary>
/// Adresse et clé d'un serveur, lues dans un fichier « perrscale.json ».
/// Tout autre réglage présent dans le fichier est ignoré : importer un serveur ne doit rien changer d'autre.
/// </summary>
public sealed record ServerFile(string ServerUrl, string? AccessKey)
{
    private const int MaxSize = 64 * 1024;

    /// <exception cref="InvalidDataException">Fichier inutilisable ; le message peut être montré tel quel.</exception>
    public static ServerFile Read(string path)
    {
        string text;
        using (var file = File.OpenRead(path))
        {
            if (file.Length > MaxSize) throw new InvalidDataException("Ce fichier est trop gros pour être une configuration de serveur.");
            // Le Bloc-notes et PowerShell ajoutent parfois une marque d'encodage, que le lecteur JSON refuserait.
            using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            text = reader.ReadToEnd();
        }

        ServerFile content;
        try { content = Json.Read<ServerFile>(Encoding.UTF8.GetBytes(text)); }
        catch (InvalidDataException e) { throw new InvalidDataException("Ce fichier n'est pas une configuration de serveur PerrScale.", e); }

        var url = content.ServerUrl?.Trim();
        if (string.IsNullOrEmpty(url)) throw new InvalidDataException("Ce fichier ne contient pas d'adresse de serveur (« serverUrl »).");
        if (ServerEndpoint.Normalize(url) is null) throw new InvalidDataException("L'adresse du serveur inscrite dans ce fichier n'est pas valide.");
        return new ServerFile(url, content.AccessKey?.Trim() is { Length: > 0 } key ? key : null);
    }
}
