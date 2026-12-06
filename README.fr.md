# VicePort

![VicePort — logo VP blanc sur un fond bleu et rose avec des silhouettes de palmiers](docs/assets/viceport-banner.jpg)

[English](README.md)

Gestionnaire Windows indépendant pour les ports communautaires de GTA VI. Il regroupe les projets en développement, leurs installations, les versions et les mesures de performance documentées.

[**Télécharger pour Windows x64**](https://github.com/delysidemanYT1/viceport/releases/latest) · [Signaler un problème](https://github.com/delysidemanYT1/viceport/issues/new/choose) · [Contribuer](CONTRIBUTING.md)

## Installer

1. Télécharge et lance **VicePort-…-Setup-x64.exe** depuis les versions GitHub.
2. Une fois installé, ouvre **VicePort** depuis le menu **Démarrer**. Windows liste le programme dans **Applications installées**.
3. Choisis **Importer le build** et sélectionne ton propre dossier Xbox compatible. **Installer le build** apparaît quand une source de téléchargement est configurée.

VicePort s’installe pour l’utilisateur Windows actuel, avec un raccourci Bureau facultatif. Le ZIP portable reste disponible. Les deux paquets visent Windows 10/11 x64 avec [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/#download-section) et incluent le runtime .NET du service. Ils sont accompagnés de leur SHA-256. Les exécutables sont distribués sans signature de code.

## Utiliser

Pour mettre à jour l’application, ouvre **Réglages → Mise à jour de VicePort**. Télécharge le paquet officiel, puis sélectionne **Installer et redémarrer**. La mise à jour vérifie le SHA-256 publié par GitHub et conserve la bibliothèque, les sauvegardes et les réglages locaux. Cette fonction est disponible à partir de la version 0.6.7.

Sur la fiche d’un port installé compatible, choisis **Series S** ou **Series X** dans **Profil Xbox**. Le choix s’applique au prochain lancement. La résolution de sortie se règle séparément.

Dans **Graphismes**, sur la fiche d’un port installé, choisis l’upscaling, le DLAA ou la génération d’images pour le prochain lancement. Les options suivent la version active du port, le GPU détecté et les composants installés. Les versions compatibles de Foxhound et VIctory-NVIDIA exposent le DLSS, et Vilocity expose le DLSS ou AMD FidelityFX. Tu peux sélectionner le dossier du SDK si VicePort ne le trouve pas.

- **Catalogue** affiche les stades documentés, les défauts de rendu et les FPS en jeu, filtrables par NVIDIA, AMD et Intel. Les valeurs manquantes s’affichent comme **Non connu**. Le tri **PC de référence** utilise les essais RTX 5070 Ti, Ryzen 7 7800X3D et 32 Go pour les versions concernées.
- **Installer** télécharge un paquet contrôlé ou compile une révision précise. Certains ports demandent une installation manuelle, expliquée dans leur fiche. Une compilation à la volée nécessite Git, Rust et les outils C++ de Visual Studio.
- **Installations** permet de lancer, d’épingler et de rétablir une version. Active **Mises à jour automatiques** dans la fiche d’un port installé pour recevoir ses mises à jour compatibles en arrière-plan. Les versions restent installées côte à côte.
- **Sauvegardes** synchronise la progression entre profils compatibles avant le lancement suivant. Ferme la partie avant de changer de port. Chaque profil conserve ses réglages et son cache. Les fichiers remplacés sont conservés dans des copies de secours. XCL utilise un stockage séparé.
- **Réglages** donne accès aux journaux, à l’import de mesures et à la configuration des transferts. Au démarrage et toutes les 15 minutes, VicePort vérifie le catalogue public et les publications GitHub des ports pris en charge. Le dernier catalogue reste disponible hors ligne. Le suivi communautaire fournit les rapports de projets. Les fiches indiquent l’état de l’installation quand aucun paquet ou parcours de compilation compatible n’est disponible.

Le code et le catalogue de l’application sont disponibles sous licence MIT. Les exécutables, archives, torrents, données et sauvegardes du jeu sont exclus de la distribution. Les ports et dépendances conservent leurs propres licences. Projet communautaire indépendant de Rockstar Games et de Take-Two Interactive.

## Compiler

Prérequis de développement sur Windows x64 : PowerShell 7, [SDK .NET 8](https://dotnet.microsoft.com/download/dotnet/8.0), [Rust MSVC](https://rustup.rs/) et [prérequis Tauri pour Windows](https://v2.tauri.app/start/prerequisites/#windows). Les outils C++ de Visual Studio doivent inclure MSVC et le SDK Windows.

```powershell
pwsh -File scripts/Build-Windows.ps1
pwsh -File scripts/Test-Windows.ps1 -PackageDirectory artifacts/VicePort-0.6.8-Windows-x64
pwsh -File scripts/Build-Installer.ps1 -PackageDirectory artifacts/VicePort-0.6.8-Windows-x64
```

La compilation produit le ZIP et son empreinte dans `artifacts/`. Le test rapide vérifie le dialogue avec le service publié, la pause, la reprise et la fin d’un transfert de démonstration en utilisant un état isolé.

| Dossier | Contenu |
| --- | --- |
| `desktop/src-tauri` | Fenêtre native et liaison avec le service |
| `desktop/ui` | Interface HTML, CSS et JavaScript |
| `desktop/Service` | Service .NET, suivi du catalogue et synchronisation des sauvegardes |
| `src/PortCatalog` | Catalogue JSON, adaptateurs, transferts, SQLite et ancienne interface WPF |

## Données locales

L’application utilise `%LOCALAPPDATA%\VicePort` pour SQLite, les installations gérées, les profils, les journaux et les fichiers temporaires. Après une mise à niveau depuis Catalogue VI, VicePort réutilise le dossier `%LOCALAPPDATA%\CatalogueGtaVI` pour préserver les accès aux installations, aux sauvegardes et aux transferts en cours. Les fichiers du jeu et les sauvegardes restent sur le PC. L’application consulte les dépôts des ports et le suivi communautaire. [GTA VI PC Race](https://vuyp.github.io/gta6-pc-race/)

Pour un transfert Xbox depuis une source que tu es autorisé à utiliser, consulte [la configuration locale](docs/configuration-locale.md). Pour ajouter des mesures ou proposer un port, consulte [le guide de contribution](CONTRIBUTING.md).
