# Contribuer à VicePort

Ouvre une issue pour signaler un problème ou proposer un port. Pour un correctif, ouvre une pull request avec une description, le comportement attendu et les vérifications effectuées. Les changements de code passent par la compilation et le test Windows de GitHub Actions.

## Ajouter une fiche

Les fiches et mesures intégrées se trouvent dans [le catalogue JSON](src/PortCatalog/Catalog/catalog.json). Pour un nouveau port, indique le dépôt public, l’auteur, la version observée, les réglages, les GPU effectivement testés et les bugs documentés. Utilise l’adaptateur `tracked` quand le parcours d’installation est encore à vérifier.

Incrémente `version` au format numérique `année.mois.jour.révision` à chaque publication du catalogue. VicePort synchronise le catalogue depuis la branche `main`.

Pour un installateur automatique, indique un paquet HTTPS publié par le projet avec SHA-256, ou une révision Git précise avec sa commande de compilation et la disposition des fichiers. Les chemins doivent désigner les fichiers du port.

Pour suivre les nouvelles publications d’un port qui garde la même disposition, indique `releaseRepo` et `followPackageAsset`. Le nom de l’archive peut utiliser `{tag}` ou `{version}` sans le préfixe `v`. Le premier paquet de référence doit inclure les instructions de lancement. Pour un changement de disposition, publie une nouvelle configuration vérifiée.

## Ajouter une mesure

Pars du [modèle JSON](src/PortCatalog/Catalog/exemple-mesures.json). Renseigne la version, le matériel, la scène, la résolution, la date et la provenance. Garde les FPS du menu dans leur champ. Les mesures absentes restent vides. Les observations visuelles reconnues par le classement sont `Correct`, `Défaut` et `Défaut majeur`. Pour une comparaison entre ports, utilise la même scène et les mêmes réglages.

Dans les issues et pièces jointes, partage les informations utiles à la reproduction. Retire les identifiants, les chemins personnels et les fichiers du jeu.
