# PerrScale

Contrôle à distance de vos ordinateurs Windows 10 et 11, en un seul exécutable, sans installation.

À utiliser uniquement sur des ordinateurs qui vous appartiennent ou que vous êtes autorisé à administrer. La personne devant l'écran voit toujours qu'une connexion est active et peut la couper.

## Démarrer

Il faut un serveur joignable par tous vos PC. Il les met en relation et sert de relais quand la connexion directe est impossible ; il ne peut pas lire les sessions.

1. Déployez le serveur : [docs/DEPLOIEMENT.md](docs/DEPLOIEMENT.md). Pour un essai sur un réseau local, lancez simplement `dist\serveur\win-x64\PerrScale.Server.exe`.
2. Copiez `dist\PerrScale.exe` sur chaque PC et ouvrez-le. Dans **réglages**, indiquez l'adresse du serveur et sa clé d'accès, ou importez-les depuis un fichier `perrscale.json`.
3. Sur le PC qui contrôle, saisissez le code affiché sur l'autre (`ABCD-2345`). Rien d'autre n'est demandé. Un code ne sert qu'une fois.

Pour accéder à un PC sans personne devant : **accès et sécurité**, activez l'accès non assisté et définissez un mot de passe permanent. Vous vous connecterez alors avec l'identifiant à 12 chiffres du PC, ou depuis la liste **ordinateurs**. La double authentification est vivement conseillée.

## Ce que fait PerrScale

| | |
|---|---|
| Écran | Temps réel, un onglet par écran distant ou tous à la fois, qualité adaptée au débit, latence affichée |
| Commande | Clavier, souris, touches Windows, presse-papiers, transfert de fichiers et de dossiers, alimentation |
| Réseau | Connexion directe entre réseaux différents, sinon relais ; reconnexion automatique |
| Ordinateurs | Liste avec état en direct, plusieurs sessions à la fois, appareils de confiance, réveil par le réseau |
| [Rendu](docs/RENDU.md) | Envoie un projet Blender (ou autre) à un PC, lance le calcul, prépare le lien SwissTransfer du résultat |
| Surveillance | Allumé, en veille ou éteint, autonomie, historique des arrêts sur 30 jours, coupures brutales |
| [Mises à jour](docs/MISES_A_JOUR.md) | Proposées dans l'application depuis votre dépôt GitHub, signées |
| [Sécurité](docs/SECURITE.md) | Chiffrement de bout en bout, double authentification, droits, journal, révocation immédiate |

## Portable ou service Windows

Certaines choses sont interdites par Windows à un programme ordinaire. Elles exigent d'installer le service, une fois, avec votre accord d'administrateur (**réglages > service Windows**).

| Situation sur le PC distant | Portable | Service |
|---|:---:|:---:|
| Contrôle, fichiers, presse-papiers, rendu, session ouverte | oui | oui |
| Écran éteint, veille automatique empêchée | oui | oui |
| Fenêtres d'un programme lancé en administrateur | vues, mais pas commandées | oui |
| Demandes d'autorisation (UAC) | non | oui |
| Session **verrouillée** : voir l'écran et la déverrouiller | oui, si activé (voir plus bas) | oui |
| Session **fermée** : s'identifier à l'écran de connexion | non | oui |
| Connexion par **code** | oui | oui, si PerrScale est ouvert et la session déverrouillée |
| Ouverture avec Windows | oui, dans les réglages, après l'ouverture de votre session | oui, dès l'allumage du PC |
| Ctrl+Alt+Suppr | non | oui |
| Accès après un redémarrage, avant toute ouverture de session | non | oui |
| PC **en veille** ou éteint | réveil par le réseau | réveil par le réseau |

**Déverrouiller sans installer le service.** Sur le PC à contrôler, activez **accueil > déverrouillage à distance** avant qu'il se verrouille, puis acceptez la demande de Windows. Rien n'est installé : l'aide disparaît quand PerrScale se ferme. Windows redemande donc votre accord à chaque ouverture. Pour ne plus avoir de demande, ou pour accéder au PC après un redémarrage, installez le service.

**Ouvrir PerrScale avec Windows.** Cochez **réglages > cet ordinateur > Ouvrir PerrScale avec Windows**. Il s'ouvre près de l'horloge, sans fenêtre. Vous pouvez aussi le désactiver dans le Gestionnaire des tâches.

**Déverrouiller un PC.** Le bouton **déverrouiller** apparaît dans la barre de contrôle, et dans la liste des ordinateurs si ce PC vous compte parmi ses appareils de confiance. Saisissez votre mot de passe ou code PIN Windows : PerrScale réveille l'écran et le tape pour vous. Vous pouvez le mémoriser pour déverrouiller ensuite en un clic. PerrScale ne contourne jamais Windows, qui vérifie toujours le mot de passe.

**PC en veille.** Aucun logiciel ne tourne sur un PC endormi. Deux solutions : empêcher la mise en veille (accès et sécurité > présence), ou activer le Wake-on-LAN dans le BIOS et la carte réseau. Dans ce second cas, quand vous êtes ailleurs, un autre de vos PC doit envoyer le signal à votre place : il doit être allumé, sur le même réseau que le PC endormi, et vous compter parmi ses appareils de confiance.

## Limites connues

- Pas de son, ni d'impression à distance.
- L'image est compressée en JPEG par zones : nette et légère pour le bureau, moins efficace qu'un codec vidéo pour un film ou un jeu.
- L'exécutable n'a pas de certificat d'éditeur : SmartScreen peut afficher un avertissement au premier lancement.
- 186 Mo sur le disque, car .NET est inclus et non compressé. Compressé, il occupait deux fois plus de mémoire. Comptez 200 à 250 Mo de mémoire, session ouverte comprise.

## Arborescence

```
src/PerrScale.Core      Protocole, chiffrement, transport, fichiers, rendu, surveillance, mises à jour
src/PerrScale.Desktop   Capture d'écran, clavier, souris, presse-papiers, état de la machine
src/PerrScale.Host      Agent hôte : authentification, droits, journal
src/PerrScale.Client    Client de contrôle : session, image, pilotage des rendus
src/PerrScale.Service   Service Windows facultatif
src/PerrScale.App       Application WPF, qui réunit tout dans PerrScale.exe
src/PerrScale.Server    Signalisation, relais et STUN (Windows ou Linux)
tests/PerrScale.Tests   Tests automatiques
outils/                 Signature des versions, préparation du dépôt GitHub
deploiement/            Docker, Caddy, systemd
```

## Compiler

Prérequis : Windows 10 ou 11 et le [SDK .NET 8](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
.\build.ps1
```

Le script lance les tests, puis remplit `dist\` : l'application, le serveur Windows et le serveur Linux. Avec `-SansTests`, il compile seulement.

Les tests déplacent brièvement le pointeur et ouvrent une bannière. Pour éviter ceux qui ont besoin d'un vrai bureau :

```powershell
dotnet test tests\PerrScale.Tests --filter "Category!=Bureau"
```

Dépendances (NuGet) : Vortice (capture d'écran), SkiaSharp (JPEG), BouncyCastle (SRP), QRCoder, et des bibliothèques système de Microsoft. Polices Archivo et Instrument Sans, sous licence OFL.

## Où sont les données

| Mode | Emplacement |
|---|---|
| Portable | `%LOCALAPPDATA%\PerrScale` |
| Clé USB | Créez un dossier `PerrScaleData` à côté de l'exécutable : tout y est rangé, avec une identité par PC |
| Service | `C:\ProgramData\PerrScale`, réservé au système et aux administrateurs |

Identité, mots de passe et réglages sont chiffrés par Windows (DPAPI) : copiés sur un autre PC, ils sont illisibles.
