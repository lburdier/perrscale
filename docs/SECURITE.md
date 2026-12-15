# Sécurité

Ce code n'a pas été audité par un tiers. Faites-le relire avant de l'utiliser dans un contexte sensible.

## Qui voit quoi

Le contenu des sessions est chiffré d'un PC à l'autre (ECDH P-256, AES-256-GCM, clés neuves à chaque connexion). Le serveur voit les identifiants, les adresses IP, les heures et les volumes relayés. Il ne voit ni les mots de passe, ni l'écran, ni les fichiers.

## Comment un appareil est admis

1. **Identité.** Chaque PC possède une clé ECDSA. Son identifiant à 12 chiffres en dérive, et la clé d'un PC connu est mémorisée : un serveur malveillant ne peut pas se faire passer pour lui.
2. **Secret.** Code temporaire affiché à l'écran, ou mot de passe permanent défini par le propriétaire. Le protocole SRP-6a prouve que vous le connaissez sans jamais le transmettre, même à un faux PC.
3. **Double authentification** (facultative) : code à 6 chiffres. Un code déjà utilisé est refusé.
4. **Droits.** Voir, contrôler, presse-papiers, lire et écrire des fichiers, alimentation : chaque message reçu est vérifié chez l'hôte. Ce qui n'est pas prévu est refusé.

Après cinq erreurs, l'attente augmente à chaque essai. Un plafond global s'ajoute.

## Garder la main

- **Bannière** toujours visible sur le PC contrôlé, avec le nom de l'appareil connecté et un bouton pour couper.
- **Révocation** d'un appareil de confiance : sa session en cours est fermée aussitôt.
- **Journal** des connexions, refus, fichiers et actions. Chaque ligne est liée à la précédente : une modification se voit. Un administrateur du PC peut toutefois supprimer le fichier entier.
- L'accès non assisté est **désactivé** tant que le propriétaire ne l'a pas configuré.

## Service Windows

Il tourne avec les droits du système, ce qui est nécessaire pour l'écran de connexion. Il ne s'installe qu'avec l'accord d'un administrateur. Les fichiers et les scripts de rendu passent par le compte de l'utilisateur connecté, pas par celui du système. Toute personne qui obtient un accès par le service contrôle l'ordinateur entier : activez la double authentification.

## Mode rendu

- Seuls les trois scripts de PerrScale peuvent être lancés, dans son propre dossier. Il faut les droits de contrôle **et** d'écriture de fichiers.
- Un projet peut contenir des scripts (Blender, `.bat`) : n'envoyez et n'acceptez que des projets de confiance.
- Le jeton Infomaniak est chiffré sur votre PC. Pendant un rendu, il passe par la session chiffrée et reste en mémoire sur le PC distant. Un administrateur de ce PC pourrait techniquement le lire : utilisez un jeton limité à SwissTransfer, et révoquez-le en cas de doute.

## Mises à jour

Une version n'est installée que si elle est signée avec votre clé privée, plus récente, et identique à l'empreinte signée. Contrôler le compte GitHub ne suffit pas pour produire une signature… **sauf si** la clé est enregistrée dans les secrets du dépôt, ce que fait la publication automatique. Pour une protection maximale, signez sur votre PC : [MISES_A_JOUR.md](MISES_A_JOUR.md).

## Conseils

- Définissez toujours `AccessKey` sur le serveur, et servez-le en HTTPS.
- Gardez la double authentification sur « à chaque connexion » pour les PC importants.
- Un PC perdu ou revendu : retirez-le des appareils de confiance de tous les autres.
