# Déploiement

## 1. Le serveur

Une petite machine Linux suffit, avec un nom de domaine qui pointe vers elle.

| Port | Usage |
|---|---|
| 80 et 443, TCP | HTTPS : signalisation et relais |
| 3478, UDP | STUN : chaque PC y apprend son adresse publique pour se connecter en direct |

Si l'UDP 3478 est fermé, tout fonctionne quand même, mais les sessions entre réseaux différents passent par le relais.

### Avec Docker

```bash
cd deploiement
cp env.exemple .env
openssl rand -hex 32     # à coller dans CLE_ACCES, et indiquez votre DOMAINE
docker compose up -d --build
```

Caddy obtient et renouvelle le certificat HTTPS tout seul.

### Sans Docker

```bash
sudo mkdir -p /opt/perrscale
sudo cp PerrScale.Server appsettings.json /opt/perrscale/     # depuis dist/serveur/linux-x64
sudo chmod 755 /opt/perrscale/PerrScale.Server
echo "PerrScale__AccessKey=$(openssl rand -hex 32)" | sudo tee /etc/perrscale.env
sudo chmod 600 /etc/perrscale.env
sudo cp perrscale.service /etc/systemd/system/                # depuis deploiement/
sudo systemctl enable --now perrscale
```

Placez ensuite un proxy HTTPS devant `127.0.0.1:5080`. Avec Caddy, le fichier `deploiement/Caddyfile` suffit. Avec nginx, pensez à transmettre les WebSockets (`Upgrade` et `Connection`) et à allonger `proxy_read_timeout`.

### Vérifier

`https://votre-domaine/health` doit répondre `"status":"ok"`.

### Options

Dans `appsettings.json`, ou en variables d'environnement préfixées par `PerrScale__`.

| Option | Rôle |
|---|---|
| `AccessKey` | Clé exigée des PC. **Indispensable sur Internet** |
| `StunPort` | Port UDP du STUN ; 0 pour le couper |
| `StunServers` | Serveurs STUN supplémentaires, `hôte:port` |
| `MaxRelaySessions` | Sessions relayées simultanées (200) |
| `RelayMbpsPerSession` | Débit maximal par session relayée ; 0 = sans limite |
| `EnableSignaling`, `EnableRelay` | Pour séparer signalisation et relais sur deux machines |
| `RelayUrl`, `RelaySecret` | Adresse publique du relais séparé, et secret commun aux deux machines |
| `TrustForwardedHeaders` | `true` uniquement derrière votre proxy : sinon, n'importe qui pourrait falsifier son adresse |

L'adresse d'écoute se règle avec la variable `Urls`. `ASPNETCORE_URLS` est ignorée, car `appsettings.json` l'emporte.

## 2. Les PC

Copiez `PerrScale.exe` où vous voulez, dans un dossier où vous avez le droit d'écrire : les mises à jour en ont besoin.

Pour ne pas saisir l'adresse et la clé du serveur sur chaque PC, préparez un fichier `perrscale.json` :

```json
{ "serverUrl": "https://perrscale.exemple.fr", "accessKey": "votre clé" }
```

Deux façons de l'utiliser :

- **réglages > serveur > importer depuis un fichier**. L'adresse et la clé sont enregistrées, chiffrées, sur le PC. Le reste du fichier est ignoré, et PerrScale demande confirmation avant de remplacer un autre serveur.
- À côté de `PerrScale.exe` : il est alors lu à chaque démarrage, tant qu'aucun réglage n'a été enregistré sur ce PC.

La clé est lisible en clair dans ce fichier : supprimez-le après l'import.

## 3. Accès permanent (facultatif)

Sur le PC à contrôler : **réglages > service Windows > installer**, puis acceptez la demande d'administrateur.

1. Vérifiez le serveur et la clé.
2. Définissez un mot de passe permanent et, de préférence, la double authentification.
3. Choisissez si Ctrl+Alt+Suppr à distance est autorisé, puis installez.

Le service est copié dans `C:\Program Files\PerrScale`. Il a son propre identifiant, affiché dans la même fenêtre : c'est celui-là qu'il faut utiliser ensuite. Le même écran permet de le retirer.

Essayez-le avant d'en dépendre : verrouillez la session, puis redémarrez le PC, en gardant un accès physique.

## 4. Réveil par le réseau (facultatif)

1. Activez le Wake-on-LAN dans le BIOS ou l'UEFI.
2. Gestionnaire de périphériques > carte réseau > gestion de l'alimentation : autorisez-la à sortir l'ordinateur de veille.
3. Désactivez le démarrage rapide de Windows si le réveil échoue après un arrêt.
4. Ouvrez une première session vers ce PC : PerrScale retient son adresse matérielle, et le bouton « réveiller » apparaît.

Le Wi-Fi le permet rarement : préférez un câble.
