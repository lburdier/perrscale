# Sécurité

Ce code n'a pas été audité par un tiers. Faites-le relire avant de l'utiliser dans un contexte sensible.

## Qui voit quoi

Le contenu des sessions est chiffré d'un PC à l'autre (ECDH P-256, AES-256-GCM, clés neuves à chaque connexion). Le serveur voit les identifiants, les adresses IP, les heures et les volumes relayés. Il ne voit ni les mots de passe, ni l'écran, ni les fichiers.

## Comment un appareil est admis

1. **Identité.** Chaque PC possède une clé ECDSA. Son identifiant à 12 chiffres en dérive, et la clé d'un PC connu est mémorisée : un serveur malveillant ne peut pas se faire passer pour lui.
2. **Secret.** Code affiché à l'écran, ou mot de passe permanent défini par le propriétaire. Le protocole SRP-6a prouve que vous le connaissez sans jamais le transmettre, même à un faux PC.
3. **Double authentification** (facultative) : code à 6 chiffres. Un code déjà utilisé est refusé.
4. **Droits.** Voir, contrôler, presse-papiers, lire et écrire des fichiers, alimentation : chaque message reçu est vérifié chez l'hôte. Ce qui n'est pas prévu est refusé.

Après cinq erreurs, l'attente augmente à chaque essai. Un plafond global s'ajoute.

## Le code de connexion

- Il compte 8 caractères. Les 4 premiers sont envoyés au serveur, qui s'en sert pour retrouver le PC. Les 4 derniers ne quittent jamais les deux ordinateurs.
- Il change dès qu'il a servi, et après cinq erreurs, quel que soit l'appareil qui les commet. Il n'expire pas avec le temps : **nouveau code** le remplace.
- Le serveur limite chaque appareil à dix recherches de code par minute. Celui qui administre le serveur connaît la moitié du code : il lui resterait environ 900 000 possibilités, avec cinq essais par code. Pour écarter ce risque, activez la confirmation à l'écran (accès et sécurité > présence).
- Quand le service est installé, un code n'ouvre qu'un accès du niveau de l'utilisateur, jamais du système.

## Garder la main

- **Bannière** toujours visible sur le PC contrôlé, avec le nom de l'appareil connecté et un bouton pour couper.
- **Révocation** d'un appareil de confiance : sa session en cours est fermée aussitôt.
- **Journal** des connexions, refus, fichiers et actions. Chaque ligne est liée à la précédente : une modification se voit. Un administrateur du PC peut toutefois supprimer le fichier entier.
- L'accès non assisté est **désactivé** tant que le propriétaire ne l'a pas configuré.

## Service Windows

Il tourne avec les droits du système, ce qui est nécessaire pour l'écran de connexion. Il ne s'installe qu'avec l'accord d'un administrateur. Les fichiers et les scripts de rendu passent par le compte de l'utilisateur connecté, pas par celui du système. Toute personne qui obtient un accès par le service contrôle l'ordinateur entier : activez la double authentification.

## Déverrouillage à distance

- Le mot de passe Windows passe par la session chiffrée, et le service (ou l'aide temporaire) le tape sur l'écran de connexion. Le PC distant ne le conserve pas. Son journal note la demande, jamais le mot de passe.
- Il n'est tapé que si l'écran de connexion est affiché, avec un seul essai, pour ne pas bloquer le compte.
- Le mémoriser est un choix, décoché d'office. Il est alors chiffré (DPAPI) sur le PC qui contrôle, seulement après une réussite, et oublié au premier échec. Un programme lancé sous votre compte Windows pourrait le lire : ne le mémorisez que sur un PC sûr.

### Sans installer le service

Windows réserve son écran de connexion aux programmes du système. Quand vous activez le déverrouillage en mode portable :

- Windows demande l'accord d'un administrateur, à chaque ouverture de PerrScale.
- PerrScale crée un service temporaire à partir d'une copie placée dans `C:\Program Files\PerrScale temporaire`, qu'un programme ordinaire ne peut pas modifier. Ce service est marqué aussitôt pour suppression. Il s'arrête avec PerrScale, et la copie est effacée. Après une coupure brutale, le service disparaît au redémarrage, et la copie à la prochaine activation.
- Cette aide ne montre et ne commande **que l'écran de connexion**. Elle ne donne accès ni au bureau, ni aux fichiers, ni aux demandes d'autorisation Windows : elle ne peut donc pas servir à les accepter à distance.
- Elle ne parle qu'à la fenêtre PerrScale qui l'a demandée.
- Tant qu'elle est active, les mises à jour sont proposées mais ne s'installent pas seules.

## Écran de verrouillage PerrScale

- **Accord.** Le PC contrôlé doit l'avoir accepté sur place, et un mot de passe doit permettre de le lever : personne ne peut être enfermé dehors à distance. L'accord se retire depuis l'accueil. Le droit clavier et souris est nécessaire pour le demander.
- **Isolement.** L'écran s'affiche sur un bureau Windows séparé, sans Explorateur ni autre programme. Une fois affiché, ce bureau est fermé à tout nouveau programme. Alt+F4, Alt+Tab, la touche Windows et Ctrl+Maj+Échap n'ont pas d'effet.
- **En cas de problème.** Si l'écran est arrêté de force, si PerrScale se ferme ou si une fenêtre étrangère y résiste, la session est verrouillée par Windows. Un compte Windows sans mot de passe est refusé, car ce repli ne protégerait rien.
- **Mot de passe.** Seule une empreinte est conservée, chiffrée avec les réglages. Après cinq erreurs, l'attente augmente à chaque essai. Il ne doit pas être celui de Windows.
- **Limites.** Ctrl+Alt+Suppr appartient à Windows et mène à ses propres choix, dont fermer la session. Le verrou ne protège ni contre un administrateur, ni contre quelqu'un qui démonte ou redémarre le PC sur un autre système. Un programme déjà lancé dans la session continue de tourner.
- **Écran de mise à jour.** Ce n'est qu'une apparence : le verrou, son isolement et son mot de passe restent les mêmes. Il cache la mention « Session verrouillée par PerrScale » jusqu'au premier clic ou à la première touche ; l'écran qui apparaît alors la montre toujours.
- **Ajouts.** Applications ouvertes (en icônes, sans titre de fenêtre), tâches et projets ne s'affichent que si l'utilisateur du PC les a choisis, et restent lisibles par toute personne devant l'écran. Ils passent à l'écran de verrouillage par un fichier du dossier de PerrScale, supprimé dès que l'écran est affiché.
- **Moniteurs.** Éteindre ou rallumer un moniteur à distance exige le droit clavier et souris. L'image continue d'être transmise : éteindre l'écran ne cache rien à celui qui contrôle le PC, seulement à la personne devant lui.
- **Garde visible à distance.** Le PC annonce au serveur s'il est sous garde ou verrouillé par PerrScale. Le serveur ne transmet cette information qu'à ses appareils de confiance, comme l'état verrouillé ou en veille.
- **Garde.** Entre le premier contact et l'affichage du verrou, les écrans sont masqués et les entrées ordinaires bloquées. Pendant ces quelques secondes, Ctrl+Maj+Échap peut encore ouvrir le Gestionnaire des tâches. Si vous vous absentez, affichez le verrou plutôt que de compter sur la garde seule.

## Activité sur place

PerrScale note quand le clavier et la souris physiques servent, et le nom de l'appareil. Il ne relève ni les touches, ni les clics, ni la position. Ces relevés restent en mémoire et disparaissent à la fermeture de PerrScale. Tout appareil connecté qui a le droit de voir l'écran peut les consulter. Les déclenchements de la garde sont, eux, inscrits au journal.

## Mode rendu

- Seuls les trois scripts de PerrScale peuvent être lancés, dans son propre dossier. Il faut les droits de contrôle **et** d'écriture de fichiers.
- Un projet peut contenir des scripts (Blender, `.bat`) : n'envoyez et n'acceptez que des projets de confiance.
- **Serveur de rendu.** Il faut les droits clavier et souris, et fichiers en lecture et en écriture. Tout se passe dans « PerrScale Rendu » de l'utilisateur du PC : les noms de fichiers reçus ne peuvent pas en sortir, et chaque fichier n'entre dans le cache qu'une fois son empreinte SHA-256 vérifiée. Blender tourne sous le compte de l'utilisateur, jamais sous SYSTEM, dans une fenêtre visible. Une scène .blend peut contenir des scripts Python : ne faites calculer que vos propres scènes.
- Le jeton Infomaniak est chiffré sur votre PC. Pendant un rendu, il passe par la session chiffrée et reste en mémoire sur le PC distant. Un administrateur de ce PC pourrait techniquement le lire : utilisez un jeton limité à SwissTransfer, et révoquez-le en cas de doute.

## Mises à jour

Une version n'est installée que si elle est signée avec votre clé privée, plus récente, et identique à l'empreinte signée. Contrôler le compte GitHub ne suffit pas pour produire une signature… **sauf si** la clé est enregistrée dans les secrets du dépôt, ce que fait la publication automatique. Pour une protection maximale, signez sur votre PC : [MISES_A_JOUR.md](MISES_A_JOUR.md).

## Conseils

- Définissez toujours `AccessKey` sur le serveur, et servez-le en HTTPS.
- Gardez la double authentification sur « à chaque connexion » pour les PC importants.
- Un PC perdu ou revendu : retirez-le des appareils de confiance de tous les autres.
