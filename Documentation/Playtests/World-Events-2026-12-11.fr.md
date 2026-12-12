# Invasions et boss mondiaux — validation du 11 décembre 2026

Base : `main` à `a43fe8d45` (PR 287). Branche locale : `codex/world-events-validation`.

## Correctifs

- Retirer un boss encore vivant, le décharger ou atteindre son délai limite ne déclenche plus une victoire ni une récompense. Une mort réelle déjà enregistrée conserve sa victoire, y compris à la limite du délai. Les contributions après la fin sont ignorées.
- Le résultat d'un boss porte maintenant l'identifiant de son apparition. Un ancien résultat ou état de fin ne ferme plus le suivi de sa nouvelle apparition. Le champ est ajouté à la fin du paquet ; les anciens champs gardent leurs indices.
- Les soins d'une invasion comptent uniquement entre défenseurs connectés, dans le monde public et dans une zone de l'affrontement. Soigner un ancien participant dans un donjon privé ou sur une carte sans rapport ne donne plus de contribution. Les soins sur le trajet actuel des envahisseurs restent comptés.
- Le résultat affiche l'EXP retournée par l'attribution serveur, avec ses bonus et restrictions, au lieu de répéter uniquement le montant de base.
- Le suivi conserve une invasion encore active lorsque l'autre se termine ; un rappel ne remplace plus ce suivi. La défense sur la carte du joueur est prioritaire, puis l'ordre des événements reste stable.
- Le panneau de résultat choisit le son d'interface de récompense pour une victoire et celui de notification pour une défaite. Les voix, la musique, le brouillard et les sons configurables existants sont conservés.
- Un test PvE déjà instable lors de la validation précédente ne dépend plus du temps de chargement de sa première attaque. L'expiration de la contre-attaque a un contrôle séparé ; les délais du jeu ne changent pas.

## Contrôles automatiques

- Suite serveur : **889 tests réussis**, dont 16 nouveaux scénarios d'événements et un contrôle d'expiration PvE. Trois contrôles conditionnels de ressources externes ne sont pas exécutés.
- Les nouveaux scénarios couvrent retrait/expiration/mort du boss, seuil de contribution, récompense unique, retour du personnage avec une nouvelle connexion, victoire/défaite/configuration invalide d'invasion et lieu des soins.
- Sept scénarios échouaient avant les correctifs serveur. Le premier passage complet a retrouvé le test PvE sensible au temps ; après stabilisation du test, la suite entière réussit.
- Contrôles d'interface : **36 rendus réussis**, résultats de victoire/défaite des deux activités, clic sur Continuer, localisation, sélection du son, invasions simultanées et conservation du suivi d'une nouvelle apparition. EN/FR/ES, 640×480, 1280×720 et 1920×1080. Les images sont des rendus des vrais contrôles avec une peau de test, pas des captures d'une partie connectée.
- Éditeurs natifs : contrôles réussis en EN/FR/ES des objectifs multiples, conditions, événements, sons, horaires, récompenses et références non chargées. L'enregistrement conserve les identifiants et les paramètres de la copie.
- Serveur : deux démarrages et arrêts propres sur l'adresse locale, sept bases SQLite intègres après chaque cycle. Le premier lancement restreint a été bloqué par la lecture matérielle Windows ; les cycles complets ont été relancés avec les droits nécessaires. API, mises à jour serveur et ouverture de ports désactivées.

## Copie isolée et médias

Répertoire privé : `%USERPROFILE%/Documents/Codex/2026-12-11/world-events-validation` ; adresse `127.0.0.1:61861`.

- Données copiées depuis la précédente validation des donjons, avec sauvegarde SQLite cohérente. Les sept bases passent le contrôle d'intégrité initial.
- Les horaires automatiques de Rat King et Polonya Invasion sont désactivés dans cette nouvelle copie pour préparer une recette contrôlée. Les définitions et contenus du serveur hébergé ne sont pas modifiés.
- Les médias existants sont réutilisés : voix d'annonce, sons de victoire/défaite, musique `another_wave.ogg`, brouillard `brume2.png` et sons génériques de résultat. Aucun nouveau pack graphique n'est revendiqué.
- **36 fichiers vérifiés** dans la copie : neuf médias d'événement et 27 sons d'interface. Ces derniers manquaient dans l'ancienne copie privée et ont été ajoutés depuis les ressources suivies du dépôt. Empreintes enregistrées, WAV PCM lisibles avec durées/fréquences, en-tête Vorbis et dimensions PNG contrôlés. Les sprites de tous les PNJ configurés et leurs cartes existent ; Rat King est bien marqué comme boss.
- Les configurations et bases sont des copies indépendantes. Les fichiers immuables partagent leur stockage avec les anciennes copies privées ou les sorties locales de compilation ; tout fichier mis à jour est d'abord détaché pour protéger sa source.
- Le client normal installé, CURRENT CLIENT & EDITOR et l'installation/branche Intel HD 3000 restent séparés et inchangés.
- Journaux, images de contrôle et données privées restent hors de Git, dans `validation-local/world-events`, `validation-local/world-events-ui` et le sous-dossier privé `evidence`.

## Recette connectée non réalisée

À la demande de Nicolas, les tests restants en jeu et l'écoute sont écartés de cette validation. Aucun résultat de recette connectée n'est revendiqué. Le serveur isolé sur `127.0.0.1:61861` est arrêté proprement (code de sortie 0) ; les correctifs, les médias et les copies privées sont conservés. Les contrôles automatiques déjà terminés restent valides. Les tentatives d'observation Windows avaient rencontré `get_window_state` puis `list_windows` en expiration. Les étapes ci-dessous sont conservées uniquement comme référence pour une éventuelle reprise.

1. Connecter deux personnages au serveur isolé, dont un inflige des dégâts et l'autre soigne réellement un défenseur blessé.
2. Déclencher Polonya Invasion depuis l'éditeur local ; vérifier annonces, transition d'ambiance, brouillard, musique, objectifs, trois vagues et vague de boss. Vérifier qu'une simple annonce ne commence pas les vagues.
3. Quitter/revenir avec un participant avant la fin ; vérifier le suivi et sa contribution. Terminer, contrôler l'EXP réelle et le son de résultat, puis vérifier qu'aucune récompense supplémentaire n'arrive au second paquet de fin.
4. Refaire une invasion perdue : aucune EXP de victoire, disparition de l'ambiance et résultat de défaite.
5. Déclencher Rat King : contrôler apparition, barre de vie, classement et récompense unique. Refaire avec expiration sans le tuer : aucune victoire ni récompense. Une nouvelle apparition doit garder sa barre malgré les anciens messages de fin.
6. Contrôler à l'écoute le volume et la cohérence des voix/musique/effets. Les tests de fichiers et de sélection des sons ne remplacent pas cette écoute.

Les sessions d'événements actives ne sont pas sauvegardées pour reprendre après un redémarrage du serveur. Les tests de reconnexion couvrent un retour avant la fin ; ils ne prouvent pas une récompense différée pour un joueur restant hors ligne. Cette validation n'active aucun événement en production et ne modifie pas le client Intel HD 3000.
