# PerrScale pour Android

Contrôle vos ordinateurs PerrScale depuis un téléphone Android (8.0 et plus). Le téléphone contrôle, il n'est jamais contrôlé.

Il parle le même protocole que la version PC : identité, chiffrement, authentification (code, mot de passe, accord sur place, code de vérification), appareils de confiance et décodage d'image viennent de `PerrScale.Core` et `PerrScale.Client`, partagés tels quels. Un PC en version 1.0.10 l'accepte sans réglage particulier. Il voit le téléphone comme un contrôleur de plus, avec le nom choisi dans les réglages de l'application.

## Ce qu'il fait

| | |
|---|---|
| Ordinateurs | Liste et état en direct (en ligne, verrouillé, en veille, hors ligne), garde et verrou PerrScale, ajout par identifiant à 12 chiffres, réveil par le réseau |
| Écran | Image en direct, choix de l'écran ou de tous les écrans, zoom à deux doigts |
| Toucher | Appui = clic, appui long = clic droit, glisser = glisser-déposer, deux doigts = défilement (ou déplacement de la vue une fois zoomé) |
| Clavier | Clavier du téléphone (accents compris), Entrée, Retour arrière, Échap, Tab, flèches, Suppr, touche Windows |
| Sécurité | Verrou PerrScale (verrouillage ou écran de mise à jour), garde, déverrouillage de Windows avec son mot de passe, Ctrl+Alt+Suppr |
| Moniteurs et alimentation | Éteindre ou rallumer chaque moniteur, verrouiller, mettre en veille, redémarrer, éteindre |

La clé d'identité du téléphone est chiffrée par une clé gardée dans le coffre d'Android. Copier les données de l'application sur un autre téléphone ne copie donc pas l'identité.

## Compiler

Il faut le SDK .NET 8 avec la charge `maui-android`, le JDK 17 et le SDK Android :

```powershell
dotnet workload install maui-android
dotnet build mobile/PerrScale.Mobile -t:InstallAndroidDependencies -f net8.0-android -p:AndroidSdkDirectory=$HOME\Android\Sdk -p:JavaSdkDirectory=$HOME\Android\jdk-17 -p:AcceptAndroidSdkLicenses=True
```

Puis, pour un APK installable :

```powershell
dotnet publish mobile/PerrScale.Mobile -f net8.0-android -c Release -p:AndroidSdkDirectory=$HOME\Android\Sdk -p:JavaSdkDirectory=$HOME\Android\jdk-17
```

L'APK signé se trouve dans `mobile/PerrScale.Mobile/bin/Release/net8.0-android/publish/fr.lburdier.perrscale-Signed.apk`. Le projet n'est pas dans `PerrScale.sln` : la version PC se compile sans les outils Android.

## Publication

Chaque version publiée (tag `vX.Y.Z`) joint `PerrScale-Android.apk` à sa release GitHub. Le workflow `.github/workflows/android.yml` le compile ; on peut aussi le lancer à la main depuis l'onglet Actions pour obtenir un APK sans publier.

L'APK publié est toujours signé par la même clé. Android n'installe une nouvelle version par-dessus l'ancienne que si les deux sont signées pareil. La clé est dans les secrets du dépôt `CLE_ANDROID` (le fichier PKCS12 en base64, alias `perrscale`) et `MOT_DE_PASSE_CLE_ANDROID`. Son empreinte SHA-256 est `EmpreinteCleAndroid` dans `Directory.Build.props` : la publication refuse un APK signé par une autre clé.

Un APK compilé avec la commande ci-dessus est signé par la clé de développement de votre PC : il ne s'installe pas par-dessus la version publiée. Pour signer avec la clé de publication :

```powershell
$env:MOT_DE_PASSE_CLE_ANDROID = '...'
dotnet publish mobile/PerrScale.Mobile -f net8.0-android -c Release -p:AndroidSdkDirectory=$HOME\Android\Sdk -p:JavaSdkDirectory=$HOME\Android\jdk-17 -p:AndroidKeyStore=true -p:AndroidSigningKeyStore=<chemin>\perrscale-android.p12 -p:AndroidSigningKeyAlias=perrscale -p:AndroidSigningStorePass=env:MOT_DE_PASSE_CLE_ANDROID -p:AndroidSigningKeyPass=env:MOT_DE_PASSE_CLE_ANDROID
```

Perdre cette clé, c'est ne plus pouvoir mettre l'application à jour : chaque téléphone devrait la désinstaller, et perdre ses réglages, avant d'installer la suivante. Gardez-en une copie hors de ce PC.
