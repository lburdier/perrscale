<#
  PerrScale - serveur de rendu, côté PC qui calcule.
  Lancé par LANCER.bat, préparé par PerrScale. N'exige aucune installation : Windows PowerShell 5.1 suffit.
  Lance une instance de Blender par carte graphique : chacune réserve l'image qu'elle calcule par un fichier vide,
  et saute celles déjà prises. Les cartes se partagent ainsi l'animation, la plus rapide en faisant le plus.
  L'avancement est écrit dans etat.json, que PerrScale lit à distance. Un fichier « ordres\arreter » arrête tout.
#>
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$Root = $PSScriptRoot
$Utf8 = New-Object System.Text.UTF8Encoding $false
$Job = [IO.File]::ReadAllText("$Root\lancement.json") | ConvertFrom-Json
$Output = "$Root\sortie"
$Stop = "$Root\ordres\arreter"
$script:Devices = @()
$script:Total = 0
$script:LastWrite = [DateTime]::MinValue
try { $Host.UI.RawUI.WindowTitle = "PerrScale - serveur de rendu : $($Job.name)" } catch { }

function Write-State([string]$Phase, [string]$Message, [switch]$Throttle) {
    if ($Throttle -and ([DateTime]::UtcNow - $script:LastWrite).TotalSeconds -lt 1.5) { return }
    $script:LastWrite = [DateTime]::UtcNow
    $state = [ordered]@{ phase = $Phase; message = $Message; devices = @($script:Devices); total = $script:Total; updated = [DateTime]::UtcNow.ToString('o') }
    [IO.File]::WriteAllText("$Root\etat.json.tmp", ($state | ConvertTo-Json -Compress), $Utf8)
    Move-Item -LiteralPath "$Root\etat.json.tmp" -Destination "$Root\etat.json" -Force
}

function Quote([string]$Text) { '"' + $Text + '"' }

function Start-Blender([string[]]$Arguments, [string]$Log) {
    $line = ($Arguments | ForEach-Object { if ($_ -match '[\s"]') { Quote $_ } else { $_ } }) -join ' '
    $process = Start-Process -FilePath $Job.blender -ArgumentList $line -NoNewWindow -PassThru -RedirectStandardOutput "$Root\$Log.txt" -RedirectStandardError "$Root\$Log-erreurs.txt"
    [void]$process.Handle   # sans cela, PowerShell perd le code de sortie
    $process
}

function Get-Done { @(Get-ChildItem -LiteralPath $Output -File -ErrorAction SilentlyContinue | Where-Object { $_.Length -gt 0 }).Count }

# Fichiers vides : images réservées par une instance arrêtée avant de les finir.
function Clear-Placeholders { Get-ChildItem -LiteralPath $Output -File -ErrorAction SilentlyContinue | Where-Object { $_.Length -eq 0 } | Remove-Item -Force -ErrorAction SilentlyContinue }

function Get-Failure([int]$Count) {
    $lines = foreach ($k in 0..($Count - 1)) {
        foreach ($log in "$Root\blender-$k.txt", "$Root\blender-$k-erreurs.txt") {
            if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Encoding UTF8 -Tail 400 | Where-Object { $_ -match 'error|erreur|exception|traceback|cannot|unable|failed' } }
        }
    }
    $lines = @($lines | Select-Object -Last 4)
    if ($lines.Count -gt 0) { $lines -join "`n" } else { "Blender s'est arrêté sans rien produire. Son journal est dans $Root." }
}

$failed = $false
$processes = @()
try {
    New-Item -ItemType Directory -Force $Output, "$Root\ordres" | Out-Null
    Write-Host "Serveur de rendu PerrScale"
    Write-Host "  Blender : $($Job.blender)"
    Write-Host "  Scène   : $($Job.scene)"
    Write-State Starting 'Recherche des cartes graphiques'

    # Quelles cartes Blender sait-il utiliser ? Il est seul à le savoir vraiment : on le lui demande.
    $kind = 'NONE'
    $names = @()
    if ($Job.device -ne 'Cpu') {
        $probe = Start-Blender @('-b', '--factory-startup', '--python-exit-code', '1', '--python', "$Root\appareils.py", '--', "$Root\appareils.json") 'appareils'
        if (-not $probe.WaitForExit(180000)) { $probe.Kill() }
        if (Test-Path -LiteralPath "$Root\appareils.json") {
            $found = [IO.File]::ReadAllText("$Root\appareils.json") | ConvertFrom-Json
            foreach ($k in 'OPTIX', 'CUDA', 'HIP', 'ONEAPI', 'METAL') {
                if ($found.devices.PSObject.Properties[$k]) { $kind = $k; $names = @($found.devices.$k); break }
            }
        }
    }
    $still = $Job.frames -eq 'Current'
    $count = if ($still -or $names.Count -eq 0) { 1 } else { $names.Count }
    $script:Devices = if ($kind -eq 'NONE') { @('processeur') } else { @($names | ForEach-Object { "$_ ($kind)" }) }
    Write-Host "  Calcul  : $($script:Devices -join ', ')"

    if (Test-Path -LiteralPath $Stop) { throw 'Arrêté avant le début du rendu.' }
    Clear-Placeholders
    for ($k = 0; $k -lt $count; $k++) {
        $arguments = @('-b', $Job.scene, '--python-exit-code', '1', '--python', "$Root\gpu.py")
        if (-not $still) {
            $arguments += @('-o', "$Output\image_####")
            if ($Job.frames -eq 'Range') { $arguments += @('-s', "$($Job.firstFrame)", '-e', "$($Job.lastFrame)") }
            $arguments += '-a'
        }
        $index = if ($still) { -1 } else { $k }
        $arguments += @('--', $kind, "$index", $(if ($still) { 'still' } else { 'anim' }), $Output, "$Root\scene.json")
        $processes += Start-Blender $arguments "blender-$k"
        if ($k -eq 0 -and $count -gt 1) { Start-Sleep -Seconds 2 }   # la première instance écrit la plage d'images
    }

    $stopped = $false
    while ($true) {
        if (-not $script:Total -and (Test-Path -LiteralPath "$Root\scene.json")) {
            $scene = [IO.File]::ReadAllText("$Root\scene.json") | ConvertFrom-Json
            $script:Total = if ($still) { 1 }
                elseif ($Job.frames -eq 'Range') { [Math]::Floor(($Job.lastFrame - $Job.firstFrame) / [Math]::Max(1, $scene.step)) + 1 }
                else { [Math]::Floor(($scene.end - $scene.start) / [Math]::Max(1, $scene.step)) + 1 }
        }
        if (Test-Path -LiteralPath $Stop) { $stopped = $true; break }
        $alive = @($processes | Where-Object { -not $_.HasExited })
        if ($alive.Count -eq 0) { break }
        $done = Get-Done
        $text = if ($script:Total) { "$done sur $($script:Total) images" } else { "$done images" }
        Write-State Rendering $text -Throttle
        Write-Host -NoNewline "`r  Rendu   : $text   "
        Start-Sleep -Milliseconds 500
    }
    Write-Host ''
    if ($stopped) {
        foreach ($p in $processes) { if (-not $p.HasExited) { & "$env:SystemRoot\System32\taskkill.exe" /pid $p.Id /t /f 2>&1 | Out-Null } }
        foreach ($p in $processes) { [void]$p.WaitForExit(10000) }
        Clear-Placeholders
        Write-State Stopped "Rendu arrêté. $(Get-Done) images terminées."
        Write-Host '  Rendu arrêté depuis PerrScale.'
    }
    else {
        Clear-Placeholders
        $done = Get-Done
        $codes = @($processes | ForEach-Object { $_.ExitCode })
        if ($done -gt 0 -and -not ($codes | Where-Object { $_ -ne 0 })) {
            Write-State Done "$done $(if ($done -eq 1) { 'image rendue' } else { 'images rendues' })"
            Write-Host "  Terminé : $done images."
        }
        else { throw (Get-Failure $count) }
    }
}
catch {
    $failed = $true
    foreach ($p in $processes) { if (-not $p.HasExited) { & "$env:SystemRoot\System32\taskkill.exe" /pid $p.Id /t /f 2>&1 | Out-Null } }
    Clear-Placeholders
    try { Write-State Failed $_.Exception.Message } catch { }
    Write-Host ''
    Write-Host "  Échec : $($_.Exception.Message)" -ForegroundColor Red
}

# Le projet n'était fait que de liens vers le cache : rien de perdu, le cache garde les fichiers pour le rendu suivant.
Remove-Item -LiteralPath "$Root\projet" -Recurse -Force -ErrorAction SilentlyContinue

if (-not $env:PERRSCALE_SANS_PAUSE) {
    # La fenêtre reste lisible un moment, surtout après une erreur, puis se ferme d'elle-même.
    $seconds = if ($failed) { 1800 } else { 15 }
    Write-Host ''
    Write-Host "  Cette fenêtre se fermera dans $seconds secondes."
    Start-Sleep -Seconds $seconds
}
