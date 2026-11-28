# Configurer une source Xbox locale

La version publique démarre avec un transfert de démonstration. Pour importer une installation existante, sélectionne le dossier du jeu depuis l’écran d’accueil. Le catalogue contrôle la présence et la taille des fichiers et utilise les empreintes disponibles. Dans **Réglages**, tu peux choisir un exécutable source. **Installer l’exécutable** vérifie ce fichier puis le place dans le dossier sélectionné.

Pour activer une source de téléchargement autorisée, crée `catalog.local.json` dans `%LOCALAPPDATA%\VicePort` et relance l’application. Pour une installation mise à niveau depuis Catalogue VI, utilise le dossier existant `%LOCALAPPDATA%\CatalogueGtaVI`. Les paramètres ci-dessous se trouvent directement à la racine de ce fichier JSON. L’inventaire de la version compatible reste dans le catalogue livré.

| Champ | Contenu |
| --- | --- |
| `defaultPath` | Dossier du jeu à détecter au démarrage |
| `data` | Objet source des données avec `uri`, `format`, `bytes`, `sha256` et `entry` |
| `binary` | Objet source de l’exécutable avec les mêmes champs |
| `localTorrent` | Objet contenant `fileName` (dans Téléchargements), `rootName` (racine du torrent), `bytes` (total des données) et `sha256` (empreinte du fichier torrent) |
| `localExecutable` | Chemin relatif à Téléchargements pour un exécutable fourni localement |

Pour une archive HTTPS, utilise le format `zip` et précise `entry` si les données se trouvent sous un dossier racine. La source HTTPS de l’exécutable accepte `file` ou `zip` avec `entry` vers le fichier. Les données BitTorrent acceptent `torrent-folder` ou `torrent-zip` via `data`, ou la configuration `localTorrent` pour un fichier fourni. Choisis `aria2c.exe` dans **Réglages** ou rends-le disponible dans le PATH. Le transfert affiche sa progression et permet de reprendre sur les fichiers partiels.
