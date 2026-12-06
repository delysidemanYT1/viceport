# Suivi du projet

- [x] Catalogue Windows, adaptateurs par port et état SQLite.
- [x] Import Xbox et transferts reprenables, avec transfert synthétique.
- [x] Interface Tauri, filtres GPU, classement et catalogue communautaire actualisé.
- [x] Installation, mises à jour et retour à la version précédente.
- [x] Synchronisation locale des sauvegardes entre adaptateurs compatibles.
- [x] Séparer la configuration privée du catalogue public.
- [x] Préparer le code source, la documentation, les modèles d’issues et la vérification Windows.
- [x] Publier le dépôt public et le paquet Windows x64.
- [x] Vérifier le téléchargement public, son SHA-256 et la reprise de la démonstration.
- [x] Vérifier la compilation et le test du paquet dans GitHub Actions.
- [x] Renommer l’application, la documentation et le paquet Windows en VicePort.
- [x] Renommer le dépôt, publier la version VicePort et vérifier sa compatibilité avec l’installation précédente.

[VicePort 0.6.2](https://github.com/delysidemanYT1/viceport/releases/tag/v0.6.2) · [Vérification Windows](https://github.com/delysidemanYT1/viceport/actions/runs/46158312367)

## Catalogue et versions en ligne

- [x] Identifier les versions installées uniquement sur le PC et vérifier les publications amont.
- [x] Synchroniser le catalogue public depuis GitHub au démarrage et périodiquement, avec un cache hors ligne.
- [x] Détecter et installer les archives vérifiées et le binaire officiel de VIctory-NVIDIA, avec retour à la version précédente.
- [x] Afficher les versions disponibles et l’état de la synchronisation dans l’interface.
- [x] Vérifier l’installation de quatre paquets amont, la détection d’une version absente du ZIP et deux mises à jour automatiques consécutives.
- [x] Vérifier le ZIP public, la synchronisation du catalogue GitHub et les tests Windows de GitHub Actions.

[VicePort 0.6.3](https://github.com/delysidemanYT1/viceport/releases/tag/v0.6.3) · [Vérification Windows](https://github.com/delysidemanYT1/viceport/actions/runs/46303059554)

## Réglages graphiques

- [x] Vérifier les commandes et les dépendances des versions prises en charge.
- [x] Ajouter les réglages graphiques par port, la détection du matériel et les motifs d’indisponibilité.
- [x] Vérifier les commandes de lancement sur des profils isolés, dont RTX 30/40/50, AMD et planification GPU désactivée.
- [x] Publier le paquet Windows, vérifier le ZIP public et relire le profil graphique après redémarrage du service.

[VicePort 0.6.4](https://github.com/delysidemanYT1/viceport/releases/tag/v0.6.4)

## Profils Xbox

- [x] Ajouter le choix Series S / Series X par port selon la version active.
- [x] Transmettre le profil à la commande du port et au réglage de VIctory-NVIDIA.
- [x] Vérifier la persistance, les versions compatibles et les arguments de lancement.
- [x] Publier et vérifier le ZIP Windows, puis relire le profil Series X et la résolution indépendante après redémarrage.

[VicePort 0.6.5](https://github.com/delysidemanYT1/viceport/releases/tag/v0.6.5)

## Visuels VicePort

- [x] Intégrer le logo fourni dans la fenêtre et l’icône Windows.
- [x] Ajouter une bannière assortie aux README.
- [x] Configurer et vérifier l’aperçu de partage GitHub.
- [x] Tester le ZIP Windows, vérifier l’icône intégrée et confirmer l’empreinte du paquet publié.

[VicePort 0.6.6](https://github.com/delysidemanYT1/viceport/releases/tag/v0.6.6)

## Mise à jour de VicePort

- [x] Vérifier les publications stables de GitHub et afficher la mise à jour dans Réglages.
- [x] Télécharger et vérifier le paquet Windows avec reprise du téléchargement.
- [x] Fermer l’application à la demande, remplacer les fichiers du paquet et redémarrer avec le même profil.
- [x] Vérifier le remplacement, le retour arrière sur fichier verrouillé et la conservation des fichiers locaux.
- [x] Publier le ZIP Windows, vérifier son empreinte sur GitHub et tester la recherche depuis le service empaqueté.

[VicePort 0.6.7](https://github.com/delysidemanYT1/viceport/releases/tag/v0.6.7)

## Installation Windows

- [x] Préparer un installateur Windows par utilisateur et un raccourci dans Démarrer.
- [x] Faire utiliser le nouvel installateur par la mise à jour des copies installées.
- [x] Vérifier l’installation et la mise à niveau sur le PC, le raccourci Démarrer, l’entrée Windows et la base locale.
- [x] Publier l’installateur et le ZIP, vérifier leurs empreintes GitHub et la sélection du paquet selon le type d’installation.

[VicePort 0.6.8](https://github.com/delysidemanYT1/viceport/releases/tag/v0.6.8)

## Nouveaux forks

- [x] Intégrer le ZIP officiel de VIctory-SandBar, son profil séparé et sa mesure externe au catalogue.
- [x] Repérer les forks publics récents de VIctory sur GitHub, les mettre en cache et éviter les doublons avec le catalogue existant.
- [x] Afficher la provenance et le statut des forks repérés et laisser les résultats de performance inconnus.
- [x] Installer VIctory-SandBar dans le profil VicePort local et passer les tests Windows de reprise et de retour de version.
- [x] Vérifier la recherche GitHub avec le paquet Windows et la visibilité hors ligne après redémarrage.
- [x] Vérifier que VicePort démarre le processus VIctory-SandBar avec le build Xbox local.
- [x] Publier la mise à jour de VicePort, vérifier les empreintes des fichiers publics et installer la 0.6.9 sur le PC.

[VicePort 0.6.9](https://github.com/delysidemanYT1/viceport/releases/tag/v0.6.9)

## Darner

- [x] Identifier la dernière version stable et faire correspondre l’empreinte du miroir à la publication de TrustNo1.
- [x] Ajouter Darner au catalogue avec un profil distinct et le suivi de ses publications.
- [x] Vérifier son installation et son SHA-256 depuis le service Windows en profil isolé, puis vérifier sa disponibilité via le catalogue public.

## GIMZZY et import du build

- [x] Identifier GIMZZY et ajouter sa fiche de suivi. L’installation reste en attente d’un paquet autonome de provenance vérifiable.
- [x] Retirer les commandes de démonstration de l’interface et ouvrir le sélecteur de dossier si aucune source de build n’est configurée.
- [x] Vérifier le paquet Windows, publier la mise à jour, comparer les empreintes GitHub et confirmer la présence de GIMZZY dans l’installation locale.

[VicePort 0.6.10](https://github.com/delysidemanYT1/viceport/releases/tag/v0.6.10)
