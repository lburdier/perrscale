# Mode rendu

Envoyez un projet à un PC distant, laissez-le calculer, récupérez un lien.

## Utilisation

1. Prenez le contrôle du PC, puis choisissez **rendu** dans la barre du haut.
2. Glissez le dossier du projet. Vous pouvez aussi coller un lien SwissTransfer existant.
3. Réglez la scène, les images et la carte graphique, puis **envoyer au rendu**.
4. Le PC distant récupère le projet, le range et propose de lancer le rendu. Acceptez sur place, ou ici avec **lancer le rendu**. Une case permet de s'en passer.
5. Dans **rendus**, le lien reste « en attente » jusqu'à la fin du dépôt. Le bouton **copier le lien** s'active ensuite.

Une fois le projet arrivé, le calcul continue même si vous fermez PerrScale. L'état s'actualise à la session suivante.

## SwissTransfer

Le site web de SwissTransfer est protégé contre les robots : un dépôt automatique anonyme n'est pas possible, et PerrScale ne contourne pas cette protection. Il passe par l'accès prévu pour les comptes, avec un jeton :

1. Dans **réglages > SwissTransfer**, choisissez « créer un jeton sur le site d'Infomaniak ». Le compte est gratuit.
2. Créez un jeton limité à SwissTransfer, et collez-le dans PerrScale.
3. **Vérifier et enregistrer.**

Limites du service gratuit, au moment de l'écriture : 50 Go par envoi, 5 envois par heure, lien valable 30 jours au plus. Un rendu en utilise deux.

Cet accès est celui de l'application mobile officielle d'Infomaniak. Il n'est pas documenté publiquement : Infomaniak peut le modifier.

**Sans jeton**, choisissez « directement » : le projet et le résultat passent par la connexion chiffrée entre vos PC. Il n'y a alors pas de lien, mais un bouton **récupérer directement**.

## Blender portable ou non

Sur le PC distant, PerrScale cherche Blender dans cet ordre : le chemin que vous indiquez, les logiciels déjà envoyés, le Bureau et les Téléchargements, puis Program Files (la version la plus récente).

Vous pouvez joindre un Blender portable (dossier ou `.zip`) au premier envoi. Il est conservé pour les rendus suivants.

Un Blender jamais réglé calcule sur le processeur. Pour la carte graphique, choisissez OptiX, CUDA, HIP ou oneAPI.

## Un autre logiciel

Choisissez « un autre programme » et indiquez une commande ou le `.bat` de votre projet. Deux variables sont fournies : `%PROJET%`, le dossier du projet, et `%SORTIE%`, le dossier dont le contenu sera renvoyé.

## Sur le PC distant

Tout est dans `C:\Users\<nom>\PerrScale Rendu`, hors de Documents pour ne pas être synchronisé par OneDrive.

```
logiciels\                   Logiciels portables, communs à tous les rendus
mon-projet-20261215-1730\
  projet\                    Vos fichiers
  rendu\                     Images calculées
  resultat\                  Archive à télécharger
  RENDU_PORTABLE.bat         Le calcul seul
  1_RECUPERER.bat            Télécharge et range, puis propose la suite
  2_LANCER_RENDU.bat         Calcule, puis dépose
  3_DEPOSER.bat              Refait seulement le dépôt
```

Ces scripts se lancent aussi d'un double-clic. Le jeton n'étant jamais écrit sur le disque, le dépôt est alors mis en attente : terminez avec **reprendre le dépôt** dans PerrScale.

Rien n'est effacé automatiquement : pensez à supprimer les anciens rendus.
