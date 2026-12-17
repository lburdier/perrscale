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
