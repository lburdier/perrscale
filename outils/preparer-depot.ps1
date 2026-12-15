<#
.SYNOPSIS
  Associe PerrScale à un dépôt GitHub : clé de signature, premier envoi du code, secret de publication.
.DESCRIPTION
  À lancer une seule fois. Exige git et GitHub CLI (gh), déjà connecté à votre compte.
  La clé privée est enregistrée hors du projet, dans votre dossier personnel : gardez-en une copie à l'abri.
  Sans elle, les applications déjà installées n'accepteront plus aucune mise à jour.
.EXAMPLE
  .\outils\preparer-depot.ps1 -Depot moncompte/perrscale
#>
param(
    [Parameter(Mandatory)][ValidatePattern('^[\w.-]+/[\w.-]+$')][string]$Depot,
    [string]$Cle = (Join-Path $HOME 'perrscale-signature.pem')
)
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path -Parent $PSScriptRoot)
function Assert-Ok([string]$Quoi) { if ($LASTEXITCODE -ne 0) { throw "$Quoi a échoué (code $LASTEXITCODE)." } }

gh auth status | Out-Null; Assert-Ok 'La vérification de la connexion à GitHub'

# 1. Clé de signature des mises à jour
$outil = 'outils\PerrScale.Publication'
if (-not (Test-Path $Cle)) { dotnet run --project $outil -v q -- cle $Cle | Out-Null; Assert-Ok 'La création de la clé'; Write-Host "Clé de signature créée : $Cle" }
$publique = dotnet run --project $outil -v q -- cle-publique $Cle; Assert-Ok 'La lecture de la clé'

# 2. Dépôt et clé publique compilés dans l'application
$props = Join-Path (Get-Location) 'Directory.Build.props'
$texte = [IO.File]::ReadAllText($props)
$texte = $texte -replace '<DepotGitHub>.*?</DepotGitHub>', "<DepotGitHub>$Depot</DepotGitHub>" -replace '<CleMiseAJour>.*?</CleMiseAJour>', "<CleMiseAJour>$publique</CleMiseAJour>"
[IO.File]::WriteAllText($props, $texte)

# 3. Dépôt git local
if (-not (Test-Path .git)) { git init -b main | Out-Null; Assert-Ok 'git init' }
git add -A; Assert-Ok 'git add'
if (git status --porcelain) { git commit -m 'PerrScale'; Assert-Ok 'git commit' }

# 4. Dépôt GitHub. Public : les PC doivent pouvoir lire les versions sans mot de passe.
$ErrorActionPreference = 'Continue'   # PowerShell 5.1 prendrait le message « dépôt introuvable » pour une erreur fatale
gh repo view $Depot 2>$null | Out-Null
$existe = $LASTEXITCODE -eq 0
$ErrorActionPreference = 'Stop'
if (-not $existe) { gh repo create $Depot --public --source . --remote origin --push; Assert-Ok 'La création du dépôt' }
else { if (-not (git remote)) { git remote add origin "https://github.com/$Depot.git" }; git push -u origin main; Assert-Ok 'git push' }
[IO.File]::ReadAllText($Cle) | gh secret set CLE_SIGNATURE --repo $Depot; Assert-Ok "L'enregistrement du secret"

Write-Host ''
Write-Host "Dépôt prêt : https://github.com/$Depot"
Write-Host 'Pour publier une version : changez <Version> dans Directory.Build.props, validez, puis'
Write-Host '  git tag -a v1.0.1 -m "Ce qui change" ; git push --follow-tags'
