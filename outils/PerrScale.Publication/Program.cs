using System.Security.Cryptography;
using PerrScale.Core.Protocol;
using PerrScale.Core.Updates;

// Outil de l'auteur : crée la clé de signature et signe les versions publiées. N'est pas distribué aux utilisateurs.
switch (args)
{
    case ["cle", var file]:
        if (File.Exists(file)) { Console.Error.WriteLine($"{file} existe déjà : une clé n'est jamais remplacée par mégarde."); return 1; }
        var (pem, publicKey) = UpdateSigning.CreateKey();
        File.WriteAllText(file, pem);
        Console.WriteLine(publicKey);
        return 0;

    case ["cle-publique", var file]:
        Console.WriteLine(UpdateSigning.PublicKeyOf(File.ReadAllText(file)));
        return 0;

    // La clé peut venir d'un fichier ou, dans GitHub Actions, de la variable CLE_SIGNATURE.
    case ["signer", var executable, var version, var notes, .. var rest]:
        if (!Version.TryParse(version, out _)) { Console.Error.WriteLine("Version attendue sous la forme 1.2.3"); return 1; }
        var key = rest is [var path] ? File.ReadAllText(path) : Environment.GetEnvironmentVariable("CLE_SIGNATURE") ?? "";
        if (key.Length == 0) { Console.Error.WriteLine("Clé de signature absente."); return 1; }
        string hash;
        using (var stream = File.OpenRead(executable)) hash = Convert.ToHexString(SHA256.HashData(stream));
        var manifest = Json.Write(new UpdateManifest(version, UpdateManifest.ExecutableName, new FileInfo(executable).Length, hash, notes, DateTimeOffset.UtcNow));
        var signature = UpdateSigning.Sign(manifest, key);
        var folder = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        File.WriteAllBytes(Path.Combine(folder, UpdateManifest.ManifestName), manifest);
        File.WriteAllBytes(Path.Combine(folder, UpdateManifest.SignatureName), signature);
        Console.WriteLine($"Version {version} signée ({hash[..16]}…). Clé publique : {UpdateSigning.PublicKeyOf(key)}");
        return 0;

    default:
        Console.Error.WriteLine("Usage : cle <fichier.pem> | cle-publique <fichier.pem> | signer <PerrScale.exe> <version> <notes> [fichier.pem]");
        return 1;
}
