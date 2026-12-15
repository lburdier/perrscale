<#
  PerrScale - mode rendu, côté PC distant.
  Lancé par 1_RECUPERER.bat, 2_LANCER_RENDU.bat et 3_DEPOSER.bat. N'exige aucune installation : Windows PowerShell 5.1 suffit.
  Fetch   : récupère le projet, le vérifie, le range, puis propose de lancer le rendu.
  Render  : exécute RENDU_PORTABLE.bat, puis enchaîne sur le dépôt.
  Deposit : réunit le dossier « rendu » dans un .zip et le dépose.
  L'avancement est écrit dans etat.json, que PerrScale lit à distance.
#>
param([ValidateSet('Fetch', 'Render', 'Deposit')][string]$Step = 'Fetch')

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
[Net.ServicePointManager]::Expect100Continue = $false
Add-Type -AssemblyName System.Net.Http, System.IO.Compression, System.IO.Compression.FileSystem

# Le jeton n'existe qu'en mémoire : on le retire de l'environnement pour que Blender et ses extensions ne le voient pas.
$Token = $env:PERRSCALE_SWISSTRANSFER
Remove-Item Env:PERRSCALE_SWISSTRANSFER -ErrorAction SilentlyContinue

$Root = Split-Path -Parent $PSScriptRoot
$Shared = Join-Path (Split-Path -Parent $Root) 'logiciels'
$Job = [IO.File]::ReadAllText("$Root\travail.json") | ConvertFrom-Json
$Http = New-Object System.Net.Http.HttpClient
$Http.Timeout = [TimeSpan]::FromMinutes(30)
$Utf8 = New-Object System.Text.UTF8Encoding $false
$script:Result = $null
$script:LastWrite = [DateTime]::MinValue

class CanceledByController : Exception { CanceledByController() : base('Annulé.') { } }

# ---------------------------------------------------------------- état et ordres

function Write-Status([string]$Phase, [string]$Message, [long]$Done = 0, [long]$Total = 0, [string]$Link = '', [switch]$Throttle) {
    if ($Throttle -and ([DateTime]::UtcNow - $script:LastWrite).TotalSeconds -lt 2) { return }
    $script:LastWrite = [DateTime]::UtcNow
    $status = [ordered]@{ phase = $Phase; message = $Message; done = $Done; total = $Total; updated = [DateTime]::UtcNow.ToString('o') }
    if ($Link) { $status.link = $Link }
    if ($script:Result) { $status.result = $script:Result.Path; $status.resultSize = $script:Result.Size; $status.resultSha256 = $script:Result.Hash }
    for ($i = 0; $i -lt 20; $i++) {
        try {
            [IO.File]::WriteAllText("$Root\etat.tmp", ($status | ConvertTo-Json -Compress), $Utf8)
            if (Test-Path -LiteralPath "$Root\etat.json") { [IO.File]::Replace("$Root\etat.tmp", "$Root\etat.json", [NullString]::Value) }
            else { [IO.File]::Move("$Root\etat.tmp", "$Root\etat.json") }
            break
        }
        catch { Start-Sleep -Milliseconds 100 }   # PerrScale est en train de lire le fichier
    }
    if (-not $Throttle) { Write-Host "  $Message" }
}

function Test-Order([string]$Name) {
    $file = "$Root\ordres\$Name"
    if (-not (Test-Path -LiteralPath $file)) { return $false }
    Remove-Item -LiteralPath $file -Force
    return $true
}

function Assert-NotCanceled { if (Test-Order 'annuler') { throw [CanceledByController]::new() } }

function Format-Size([long]$Bytes) { if ($Bytes -ge 1GB) { '{0:n1} Go' -f ($Bytes / 1GB) } else { '{0:n1} Mo' -f ($Bytes / 1MB) } }

# ---------------------------------------------------------------- SwissTransfer

function Invoke-Api([string]$Method, [string]$Path, $Body = $null, [switch]$Authenticated, [string]$Password = '') {
    $verb = New-Object System.Net.Http.HttpMethod $Method
    $request = New-Object System.Net.Http.HttpRequestMessage $verb, "$($Job.api)/$Path"
    $request.Headers.Accept.ParseAdd('application/json')
    if ($Authenticated) { $request.Headers.Authorization = New-Object System.Net.Http.Headers.AuthenticationHeaderValue 'Bearer', $Token }
    if ($Password) { [void]$request.Headers.TryAddWithoutValidation('Transfer-Password', $Password) }
    if ($null -ne $Body) { $request.Content = New-Object System.Net.Http.StringContent (ConvertTo-Json $Body -Depth 6 -Compress), $Utf8, 'application/json' }
    $response = $Http.SendAsync($request).GetAwaiter().GetResult()
    $text = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    if (-not $response.IsSuccessStatusCode) {
        switch ([int]$response.StatusCode) {
            401 { throw 'Le jeton SwissTransfer est refusé ou expiré.' }
            403 { throw "SwissTransfer refuse l'accès : mot de passe du lien manquant, ou jeton sans les droits nécessaires." }
            404 { throw "Ce lien SwissTransfer n'existe pas ou a expiré." }
            429 { throw 'SwissTransfer limite le nombre de dépôts (5 par heure). Réessayez plus tard.' }
            default { throw "SwissTransfer a répondu par une erreur ($_)." }
        }
    }
    if ($text) { return ($text | ConvertFrom-Json).data }
}

function Receive-File($File, [string]$Target, [long]$Before, [long]$Total) {
    New-Item -ItemType Directory -Force (Split-Path -Parent $Target) | Out-Null
    $part = "$Target.part"
    for ($attempt = 1; ; $attempt++) {
        try {
            $position = 0L
            if (Test-Path -LiteralPath $part) { $position = (Get-Item -LiteralPath $part).Length }
            if ($position -gt $File.size) { Remove-Item -LiteralPath $part; $position = 0L }
            if ($position -lt $File.size -or $File.size -eq 0) {
                # L'adresse signée expire au bout d'une heure : on en demande une neuve à chaque reprise.
                $signed = Invoke-Api GET "links/$($Job.link)/files/$($File.id)" -Password $Job.linkPassword
                $request = [Net.HttpWebRequest]::Create($signed.url)
                $request.ReadWriteTimeout = 60000
                if ($position -gt 0) { $request.AddRange($position) }
                $response = $request.GetResponse()
                try {
                    $resumed = [int]$response.StatusCode -eq 206
                    if (-not $resumed) { $position = 0L }
                    $mode = if ($resumed) { [IO.FileMode]::Append } else { [IO.FileMode]::Create }
                    $output = New-Object System.IO.FileStream $part, $mode
                    try {
                        $source = $response.GetResponseStream()
                        $buffer = New-Object byte[] 1048576
                        while (($read = $source.Read($buffer, 0, $buffer.Length)) -gt 0) {
                            $output.Write($buffer, 0, $read)
                            $position += $read
                            Assert-NotCanceled
                            Write-Status Download 'Téléchargement du projet' ($Before + $position) $Total -Throttle
                        }
                    }
                    finally { $output.Dispose() }
                }
                finally { $response.Dispose() }
            }
            if ($position -ne $File.size) { throw 'Téléchargement incomplet.' }
            Move-Item -LiteralPath $part $Target -Force
            return
        }
        catch {
            if ($_.Exception.GetBaseException() -is [CanceledByController] -or $attempt -ge 8) { throw }
            Write-Host "  Coupure ($($_.Exception.GetBaseException().Message)) : reprise dans $(5 * $attempt) s"
            Start-Sleep -Seconds (5 * $attempt)
        }
    }
}

function Send-File([string]$File) {
    $size = (Get-Item -LiteralPath $File).Length
    if ($size -gt 50000000000) { throw 'Le résultat dépasse 50 Go, la limite de SwissTransfer. Récupérez-le directement depuis PerrScale.' }
    $base = if ($Job.account) { "accounts/$($Job.account)/transfers" } else { 'transfers' }
    $body = [ordered]@{
        title = "$($Job.name) - rendu"; language = 'fr'; expires_in_days = $Job.validityDays; max_download = 20; recipients = @()
        files = @(@{ path = [IO.Path]::GetFileName($File); size = $size; mime_type = 'application/zip' })
    }
    if ($Job.resultPassword) { $body.password = $Job.resultPassword }
    $transfer = Invoke-Api POST $base $body -Authenticated
    $target = "transfers/$($transfer.id)/files/$($transfer.files[0].id)"
    $chunk = [long][Math]::Min(50MB, [Math]::Max(10MB, [Math]::Ceiling($size / 200)))
    $stream = [IO.File]::OpenRead($File)
    try {
        $etags = @(); $sent = 0L
        while ($sent -lt $size) {
            $buffer = New-Object byte[] ([Math]::Min($chunk, $size - $sent))
            $filled = 0
            while ($filled -lt $buffer.Length) { $filled += $stream.Read($buffer, $filled, $buffer.Length - $filled) }
            $slot = if ($size -le $chunk) { $target } else { "$target/chunks/$($etags.Count + 1)" }
            for ($attempt = 1; ; $attempt++) {
                try {
                    $signed = Invoke-Api POST $slot -Authenticated
                    # Le jeton ne part jamais vers le serveur de stockage : seule l'adresse signée l'autorise.
                    $content = New-Object System.Net.Http.ByteArrayContent (, $buffer)
                    $content.Headers.ContentType = New-Object System.Net.Http.Headers.MediaTypeHeaderValue 'application/octet-stream'
                    $response = $Http.PutAsync($signed.url, $content).GetAwaiter().GetResult()
                    if (-not $response.IsSuccessStatusCode) { throw "Le stockage a refusé un morceau ($([int]$response.StatusCode))." }
                    break
                }
                catch { if ($attempt -ge 5) { throw }; Start-Sleep -Seconds (5 * $attempt) }
            }
            $sent += $buffer.Length
            if ($size -gt $chunk) {
                $values = $null
                if (-not $response.Headers.TryGetValues('ETag', [ref]$values)) { throw 'Réponse inattendue du stockage SwissTransfer.' }
                $etags += @{ etag = @($values)[0]; chunk_index = $etags.Count + 1 }
            }
            Assert-NotCanceled
            Write-Status Deposit 'Dépôt du résultat sur SwissTransfer' $sent $size -Throttle
        }
        if ($size -le $chunk) { Invoke-Api PATCH $target -Authenticated | Out-Null } else { Invoke-Api PATCH $target @{ etags = @($etags) } -Authenticated | Out-Null }
        $completed = Invoke-Api PATCH "$base/$($transfer.id)" @{ status = 'completed' } -Authenticated
        return "https://www.swisstransfer.com/dl/$($completed.link.id)"
    }
    catch {
        try { Invoke-Api PATCH "$base/$($transfer.id)" @{ status = 'cancelled' } -Authenticated | Out-Null } catch { }
        throw
    }
    finally { $stream.Dispose() }
}

# ---------------------------------------------------------------- étapes

function Invoke-Fetch {
    $inbox = "$Root\reception"
    $package = "$inbox\projet.zip"
    if ($Job.link -and -not (Test-Path -LiteralPath $package)) {
        Write-Status Download 'Lecture du lien SwissTransfer'
        $files = @((Invoke-Api GET "links/$($Job.link)?with=transfer" -Password $Job.linkPassword).transfer.files)
        $total = [long]($files | Measure-Object size -Sum).Sum
        $free = (New-Object System.IO.DriveInfo ([IO.Path]::GetPathRoot($Root))).AvailableFreeSpace
        if ($free -lt 2 * $total) { throw "Espace disque insuffisant : $(Format-Size (2 * $total)) nécessaires, $(Format-Size $free) libres." }
        $before = 0L
        foreach ($file in $files) {
            $target = [IO.Path]::GetFullPath((Join-Path $inbox ($file.path -replace '/', '\')))
            if (-not $target.StartsWith("$inbox\", [StringComparison]::OrdinalIgnoreCase)) { throw "Nom de fichier refusé : $($file.path)" }
            if (-not (Test-Path -LiteralPath $target)) { Receive-File $file $target $before $total }
            $before += $file.size
        }
    }

    Write-Status Organize 'Vérification et rangement des fichiers'
    foreach ($old in 'projet', 'logiciels') { if (Test-Path -LiteralPath "$Root\$old") { Remove-Item -LiteralPath "$Root\$old" -Recurse -Force } }
    if ($Job.packageSha256) {
        # Paquet préparé par PerrScale : son empreinte est arrivée par la connexion chiffrée, pas par SwissTransfer.
        if ((Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -ne $Job.packageSha256) {
            Remove-Item -LiteralPath $package
            throw 'Le projet reçu est altéré. Relancez la récupération.'
        }
        [IO.Compression.ZipFile]::ExtractToDirectory($package, $Root)
    }
    else {
        New-Item -ItemType Directory -Force "$Root\projet" | Out-Null
        foreach ($item in Get-ChildItem -LiteralPath $inbox) {
            if ($item.Extension -eq '.zip') { [IO.Compression.ZipFile]::ExtractToDirectory($item.FullName, "$Root\projet") }
            else { Copy-Item -LiteralPath $item.FullName "$Root\projet" -Recurse }
        }
    }
    Remove-Item -LiteralPath $inbox -Recurse -Force

    # Les logiciels portables vont dans un dossier commun : inutile de les renvoyer au rendu suivant.
    if (Test-Path -LiteralPath "$Root\logiciels") {
        New-Item -ItemType Directory -Force $Shared | Out-Null
        foreach ($item in Get-ChildItem -LiteralPath "$Root\logiciels") {
            $name = if ($item.PSIsContainer) { $item.Name } else { $item.BaseName }
            if (Test-Path -LiteralPath "$Shared\$name") { continue }
            if ($item.PSIsContainer) { Move-Item -LiteralPath $item.FullName "$Shared\$name" }
            elseif ($item.Extension -eq '.zip') { [IO.Compression.ZipFile]::ExtractToDirectory($item.FullName, "$Shared\$name") }
        }
        Remove-Item -LiteralPath "$Root\logiciels" -Recurse -Force
    }
}

function Wait-Agreement {
    Write-Status Ready 'Projet prêt : le rendu peut être lancé'
    Write-Host ''
    Write-Host "  Lancer le rendu de « $($Job.name) » maintenant ?  [O] oui   [N] plus tard" -ForegroundColor White
    while ($true) {
        if (Test-Order 'lancer') { return $true }
        Assert-NotCanceled
        $key = $null
        try { if ([Console]::KeyAvailable) { $key = [Console]::ReadKey($true).KeyChar } } catch { }   # pas de clavier disponible
        if ($key -in 'o', 'O', 'y', 'Y') { return $true }
        if ($key -in 'n', 'N') {
            Write-Status Ready 'Remis à plus tard sur le PC distant'
            Write-Host '  Pour lancer le rendu : 2_LANCER_RENDU.bat, ou le bouton « lancer » de PerrScale.'
            return $false
        }
        Write-Status Ready 'Projet prêt : le rendu peut être lancé' -Throttle
        Start-Sleep -Milliseconds 300
    }
}

function Invoke-Render {
    New-Item -ItemType Directory -Force "$Root\rendu" | Out-Null
    Write-Status Render 'Rendu en cours' 0 $Job.expectedFrames
    $env:PERRSCALE_SUIVI = '1'
    $process = Start-Process $env:ComSpec "/d /c `"`"$Root\RENDU_PORTABLE.bat`"`"" -NoNewWindow -PassThru
    [void]$process.Handle   # sans cela, PowerShell perd le code de sortie
    try {
        while (-not $process.WaitForExit(1000)) {
            Assert-NotCanceled
            $images = @(Get-ChildItem -LiteralPath "$Root\rendu" -File -Recurse)
            Write-Status Render 'Rendu en cours' $images.Count $Job.expectedFrames -Throttle
        }
    }
    catch {
        $ErrorActionPreference = 'Continue'
        & "$env:SystemRoot\System32\taskkill.exe" /pid $process.Id /t /f 2>&1 | Out-Null
        $ErrorActionPreference = 'Stop'
        throw
    }
    switch ($process.ExitCode) {
        0 { }
        93 { throw "Le rendu n'a produit aucun fichier. Consultez la fenêtre du PC distant." }
        94 { throw "Blender est introuvable sur ce PC. Joignez un Blender portable au projet, ou décompressez-en un dans « $Shared »." }
        95 { throw 'La scène .blend est introuvable dans le projet.' }
        default { throw "Le rendu s'est arrêté sur une erreur (code $_). Consultez la fenêtre du PC distant." }
    }
}

function Invoke-Deposit {
    $files = @(Get-ChildItem -LiteralPath "$Root\rendu" -File -Recurse -ErrorAction SilentlyContinue)
    if ($files.Count -eq 0) { throw 'Le dossier « rendu » est vide : rien à déposer.' }
    $folder = "$Root\resultat"
    New-Item -ItemType Directory -Force $folder | Out-Null
    $zip = "$folder\$(Split-Path -Leaf $Root)-rendu.zip"
    Write-Status Deposit 'Préparation du résultat' 0 $files.Count
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip }
    $archive = [IO.Compression.ZipFile]::Open($zip, 'Create')
    try {
        $count = 0
        foreach ($file in $files) {
            $name = $file.FullName.Substring("$Root\rendu\".Length) -replace '\\', '/'
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $name, 'Fastest')
            $count++
            Assert-NotCanceled
            Write-Status Deposit 'Préparation du résultat' $count $files.Count -Throttle
        }
    }
    finally { $archive.Dispose() }
    $script:Result = @{ Path = $zip; Size = (Get-Item -LiteralPath $zip).Length; Hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash }

    if ($Job.resultTransfer -eq 'Direct') { Write-Status Done 'Rendu terminé : résultat prêt à être récupéré'; return }
    if (-not $Token) { Write-Status AwaitingToken "Rendu terminé, dépôt en attente. Reprenez-le depuis PerrScale, ou déposez vous-même « $zip » sur swisstransfer.com."; return }
    Write-Status Deposit 'Dépôt du résultat sur SwissTransfer' 0 $script:Result.Size
    $link = Send-File $zip
    Write-Status Done 'Rendu terminé et déposé' $script:Result.Size $script:Result.Size $link
    Write-Host "  $link" -ForegroundColor White
}

# ---------------------------------------------------------------- déroulement

try { $lock = New-Object System.IO.FileStream "$Root\travail.verrou", 'OpenOrCreate', 'ReadWrite', 'None' }
catch { Write-Host '  Ce rendu est déjà en cours dans une autre fenêtre.'; Start-Sleep 5; exit 1 }

$failed = $false
try {
    Write-Host ''
    Write-Host "  perrscale / rendu / $($Job.name)" -ForegroundColor White
    Write-Host ''
    Remove-Item -Path "$Root\ordres\*" -Force -ErrorAction SilentlyContinue
    # Empêche la mise en veille tant que cette fenêtre travaille ; l'écran peut s'éteindre.
    $power = Add-Type -PassThru -Name Power -Namespace PerrScale -MemberDefinition '[DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint flags);'
    [void]$power::SetThreadExecutionState([uint32]2147483649)

    $continue = $true
    if ($Step -eq 'Fetch') {
        Invoke-Fetch
        $continue = $Job.autoStart -or (Wait-Agreement)
    }
    if ($continue) {
        if ($Step -ne 'Deposit') { Invoke-Render }
        Invoke-Deposit
    }
}
catch {
    $cause = $_.Exception.GetBaseException()
    if ($cause -is [CanceledByController]) { Write-Status Canceled 'Annulé depuis PerrScale' }
    else { $failed = $true; Write-Status Failed $cause.Message }
}
finally { $lock.Dispose(); Remove-Item -LiteralPath "$Root\travail.verrou" -Force -ErrorAction SilentlyContinue }

if (-not $env:PERRSCALE_SANS_PAUSE) {
    # La fenêtre reste lisible un moment, surtout après une erreur, puis se ferme d'elle-même.
    $seconds = if ($failed) { 1800 } else { 20 }
    $until = [DateTime]::UtcNow.AddSeconds($seconds)
    Write-Host ''
    Write-Host '  Appuyez sur une touche pour fermer cette fenêtre.'
    try { while ([DateTime]::UtcNow -lt $until -and -not [Console]::KeyAvailable) { Start-Sleep -Milliseconds 200 } } catch { }
}
exit [int]$failed
