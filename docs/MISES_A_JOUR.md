# Mises à jour par GitHub

PerrScale consulte votre dépôt au démarrage, puis toutes les 12 heures. S'il trouve une version plus récente et correctement signée, il la propose en haut de la fenêtre. Un réglage permet de l'installer sans demander, quand aucune session n'est ouverte.

## Préparer le dépôt, une seule fois

Il faut git et [GitHub CLI](https://cli.github.com), connecté à votre compte.

```powershell
.\outils\preparer-depot.ps1 -Depot votrecompte/perrscale
```

Le script crée la clé de signature, inscrit le dépôt et la clé publique dans `Directory.Build.props`, puis **crée un dépôt public et y envoie le code**. Public, car vos PC doivent pouvoir lire les versions sans mot de passe GitHub.

Recompilez ensuite avec `.\build.ps1` et distribuez ce nouvel exécutable : les précédents ne connaissent pas le dépôt.

Le code et l'adresse e-mail de vos commits git seront visibles de tous. Pour masquer cette adresse, activez l'option correspondante dans les réglages e-mail de GitHub, et configurez git avec l'adresse « noreply » qu'il propose. `perrscale.json`, `.env` et les fichiers `.pem` ne sont jamais envoyés.

> La clé privée est dans votre dossier personnel, `perrscale-signature.pem`. Gardez-en une copie à l'abri. Perdue, les applications installées refuseront toute mise à jour. Volée, elle permet d'en fabriquer de fausses.

## Publier une version

1. Changez `<Version>` dans `Directory.Build.props`, puis validez ce changement.
2. Posez le tag correspondant :

```powershell
git tag -a v1.0.1 -m "Ce qui change"
```

```powershell
git push --follow-tags
```

GitHub teste, compile, signe et publie. Le message du tag est affiché dans la proposition de mise à jour.

## Garder la clé hors de GitHub

Plus sûr, mais manuel. Supprimez le secret `CLE_SIGNATURE` et le fichier `.github/workflows/publication.yml`, puis, sur votre PC :

```powershell
.\build.ps1
```

```powershell
dotnet run --project outils\PerrScale.Publication -- signer dist\PerrScale.exe 1.0.1 "Ce qui change" $HOME\perrscale-signature.pem
```

```powershell
gh release create v1.0.1 dist\PerrScale.exe dist\mise-a-jour.json dist\mise-a-jour.sig
```

## Le service Windows

Il ne se met pas à jour seul : il tourne avec les droits du système. Quand l'application est plus récente que lui, **réglages > service Windows** affiche « mettre à jour » et demande votre accord d'administrateur.
