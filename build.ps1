<#
.SYNOPSIS
  Compile, teste et publie PerrScale dans le dossier dist\.
.PARAMETER SansTests
  Ne lance pas la suite de tests (elle ouvre brièvement une bannière et déplace le pointeur).
#>
param([switch]$SansTests)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

function Invoke-Dotnet { & dotnet @args; if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) a échoué (code $LASTEXITCODE)." } }

if (-not $SansTests) { Invoke-Dotnet test tests\PerrScale.Tests -c Release -nologo -v q }

$autonome = '-c', 'Release', '-nologo', '-v', 'q', '--self-contained', 'true', '-p:PublishSingleFile=true', '-p:DebugType=none', '-p:DebugSymbols=false'
if (Test-Path dist) { Remove-Item dist -Recurse -Force }
# L'application n'est pas compressée : un exécutable compressé tient en 98 Mo sur le disque mais occupe deux fois plus de mémoire.
Invoke-Dotnet publish src\PerrScale.App -r win-x64 -o dist @autonome '-p:IncludeNativeLibrariesForSelfExtract=true' '-p:PublishReadyToRun=true'   # guillemets : PowerShell 7 couperait ces options en deux
New-Item -ItemType Directory dist\licences | Out-Null
Copy-Item src\PerrScale.App\Assets\Fonts\OFL-*.txt dist\licences   # licence des polices embarquées, à distribuer avec le programme
foreach ($rid in 'win-x64', 'linux-x64') { Invoke-Dotnet publish src\PerrScale.Server -r $rid -o "dist\serveur\$rid" @autonome '-p:EnableCompressionInSingleFile=true' }

Get-ChildItem dist -Recurse -File | ForEach-Object {
    [pscustomobject]@{ Fichier = $_.FullName.Substring($PSScriptRoot.Length + 1); Mo = [math]::Round($_.Length / 1MB, 1); SHA256 = (Get-FileHash $_.FullName).Hash.Substring(0, 16) + '…' }
} | Format-Table -AutoSize
