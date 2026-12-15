using System.Text;

namespace PerrScale.Core.Rendering;

/// <summary>Produit les fichiers déposés à côté du projet sur le PC distant. Tout reste lisible et relançable à la main.</summary>
public static class RenderScripts
{
    /// <summary>Dans le dossier personnel, et non dans Documents, souvent synchronisé par OneDrive : des gigaoctets de rendu partiraient en ligne.</summary>
    public const string RootPlace = "Dossier personnel", RootFolder = "PerrScale Rendu";

    public static string FileName(RenderStep step) => step switch
    {
        RenderStep.Fetch => "1_RECUPERER.bat",
        RenderStep.Render => "2_LANCER_RENDU.bat",
        RenderStep.Deposit => "3_DEPOSER.bat",
        _ => throw new ArgumentOutOfRangeException(nameof(step))
    };

    public static IEnumerable<(string Path, byte[] Content)> Build(RenderSettings settings, RenderJobFile job)
    {
        yield return ("travail.json", Protocol.Json.Write(job));
        yield return ("RENDU_PORTABLE.bat", Batch(settings.Tool == RenderTool.Blender ? Blender(settings) : Custom(settings)));
        foreach (var step in Enum.GetValues<RenderStep>()) yield return (FileName(step), Batch(Starter(step)));
        using var script = typeof(RenderScripts).Assembly.GetManifestResourceStream("perrscale-rendu.ps1")!;
        using var copy = new MemoryStream();
        script.CopyTo(copy);
        yield return (@"scripts\perrscale-rendu.ps1", copy.ToArray());
    }

    private static byte[] Batch(string text) => new UTF8Encoding(false).GetBytes(text.ReplaceLineEndings("\r\n"));

    /// <summary>Valeur placée entre guillemets dans un .bat : ni guillemet, ni saut de ligne, et les « % » restent littéraux.</summary>
    private static string Quote(string value) => new string([.. value.Where(c => c != '"' && !char.IsControl(c))]).Replace("%", "%%");

    private static string Starter(RenderStep step) => $"""
        @echo off
        chcp 65001 >nul
        title PerrScale - rendu
        rem Laisse Windows PowerShell retrouver ses propres modules, quel que soit le programme qui a ouvert cette fenetre.
        set "PSModulePath="
        "%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\perrscale-rendu.ps1" -Step {step}

        """;

    private static string Header(string name) => $"""
        @echo off
        rem ---------------------------------------------------------------
        rem  RENDU_PORTABLE - {new string([.. name.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_')])}
        rem  Genere par PerrScale. Les resultats arrivent dans le dossier "rendu".
        rem ---------------------------------------------------------------
        chcp 65001 >nul
        setlocal EnableExtensions DisableDelayedExpansion
        set "PROJET=%~dp0projet"
        set "SORTIE=%~dp0rendu"
        if not exist "%SORTIE%" mkdir "%SORTIE%"
        cd /d "%PROJET%" || exit /b 95

        """;

    /// <summary>Ouvert seul, à la main, RENDU_PORTABLE.bat enchaîne aussi sur le dépôt.</summary>
    private const string Footer = """

        dir /b /s /a-d "%SORTIE%" 2>nul | findstr "^" >nul || exit /b 93
        if not defined PERRSCALE_SUIVI call "%~dp03_DEPOSER.bat"
        exit /b 0

        """;

    private static string Blender(RenderSettings s)
    {
        var frames = (s.FirstFrame, s.LastFrame) switch
        {
            ({ } a, { } b) when a == b => $"-f {a}",
            ({ } a, { } b) => $"-s {a} -e {b} -a",
            _ => "-a"
        };
        var scene = s.Scene is null ? "" : @"%PROJET%\" + Quote(s.Scene.Replace('/', '\\'));
        var format = string.IsNullOrEmpty(s.Format) ? "" : $"-F {Word(s.Format)} ";
        var device = string.IsNullOrEmpty(s.CyclesDevice) ? "" : $" -- --cycles-device {Word(s.CyclesDevice)}";
        return Header(s.Name) + $"""

            rem --- Scene
            set "SCENE={scene}"
            if not defined SCENE for /r "%PROJET%" %%F in (*.blend) do if not defined SCENE set "SCENE=%%F"
            if not defined SCENE exit /b 95
            if not exist "%SCENE%" exit /b 95

            rem --- Blender : chemin impose, sinon version portable, sinon version installee la plus recente
            set "BLENDER={Quote(s.BlenderPath ?? "")}"
            if defined BLENDER if exist "%BLENDER%\blender.exe" set "BLENDER=%BLENDER%\blender.exe"
            if defined BLENDER goto trouve
            for /d %%D in ("%~dp0..\logiciels\*") do call :chercher "%%~fD"
            for /d %%D in ("%USERPROFILE%\Desktop\blender*" "%USERPROFILE%\Downloads\blender*" "%OneDrive%\Desktop\blender*" "%OneDrive%\Bureau\blender*") do call :chercher "%%~fD"
            if defined BLENDER goto trouve
            for /d %%D in ("%ProgramFiles%\Blender Foundation\Blender *") do if exist "%%D\blender.exe" set "BLENDER=%%D\blender.exe"
            :trouve
            if not defined BLENDER exit /b 94
            if not exist "%BLENDER%" exit /b 94
            echo   Blender : %BLENDER%
            echo   Scene   : %SCENE%

            rem --- Rendu
            "%BLENDER%" -b "%SCENE%" -o "%SORTIE%\image_####" {format}{frames}{device}
            if errorlevel 1 exit /b %errorlevel%

            """ + Footer + """

            :chercher
            if defined BLENDER exit /b 0
            if exist "%~1\blender.exe" set "BLENDER=%~1\blender.exe"
            for /d %%E in ("%~1\*") do if not defined BLENDER if exist "%%E\blender.exe" set "BLENDER=%%E\blender.exe"
            exit /b 0

            """;
    }

    /// <summary>Option simple de Blender (PNG, OPTIX…) : lettres, chiffres, « _ » et « + » seulement.</summary>
    private static string Word(string value) => value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '+') ? value : throw new ArgumentException($"Option refusée : {value}");

    private static string Custom(RenderSettings s) => Header(s.Name) + $"""

        rem --- Commande choisie dans PerrScale. Elle doit ecrire ses resultats dans le dossier SORTIE.
        rem     Certains PC interdisent a cmd de chercher dans le dossier courant : on ajoute le projet au PATH.
        set "PATH=%PROJET%;%PATH%"
        call {(s.Command ?? "").ReplaceLineEndings(" ").Trim()}
        if errorlevel 1 exit /b %errorlevel%

        """ + Footer;
}
