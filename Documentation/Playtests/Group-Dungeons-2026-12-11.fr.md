# Donjons en groupe et matchmaking — validation du 11 décembre 2026

Base : `main` à `b655bb8f6` (PR 286). Branche locale : `codex/group-dungeons-validation`.

## Correctifs

- Une actualisation ou l'ouverture de la fenêtre ne peut plus absorber une inscription ou une confirmation en attente. La limitation de fréquence conserve la décision jusqu'à son traitement.
- Quitter/refuser passe avant les actualisations et confirmations déjà en attente. Un départ attend tant qu'un refus reste à traiter. Une ancienne connexion ne peut pas soumettre une action pour la nouvelle session du personnage.
- La liste des participants conserve son défilement pendant les actualisations du même groupe. Un nouveau groupe revient à sa première ligne.
- Aucun changement de protocole, de format de sauvegarde ou de texte joueur ; EN/FR/ES sont conservés.

## Contrôles réalisés

| Contrôle | Résultat |
| --- | --- |
| Suite serveur complète | 872 tests réussis, dont 16 nouveaux cas d'intégration groupe/donjon. Les tests conditionnels sur certaines ressources externes ne sont pas exécutés. |
| Parcours serveur | Inscription, clics rapprochés, refus prioritaire, consentement de chacun, expiration, invalidation après combat/changement de groupe/configuration ou reconnexion. |
| Entrée native | Téléportation réelle des joueurs dans la même instance, avec instances rejoignables activées et désactivées ; aucune tentative avant l'entrée complète ; pas de double comptage. |
| Échec d'entrée | Trois participants dont un refuse la téléportation : restauration des positions et des groupes initiaux, sans compter de tentative. |
| Donjon actif | Abandon individuel sans expulser les autres, reconnexion dans la même instance et le même groupe, récompense unique au membre restant et aucune au joueur ayant abandonné. |
| Interface Gwen | 18 rendus : donjon à deux et groupe naval à treize, EN/FR/ES, 640×480, 1280×720 et 1920×1080. Actions, jeton de confirmation, défilement, remplacement du groupe et médias absents vérifiés. |
| Éditeur Windows | Sélection par identifiant, paramètres, destinations, sélecteurs d'images/sons et aller-retour de configuration vérifiés en EN/FR/ES. |
| Médias | Deux PNG et sept WAV existants vérifiés : empreintes, format, durée, niveau maximal et extrémités silencieuses. Copie identique vérifiée dans les sorties client, éditeur et le client isolé. |
| Serveur isolé | Deux démarrages/arrêts propres sur `127.0.0.1:61860` ; sept bases SQLite intègres après chaque cycle. API, mises à jour serveur et ouverture de ports désactivées. |

Les quatre cas de clic perdu échouaient avant le correctif serveur. Le contrôle de maintien du défilement échouait avant le correctif client. Le premier passage étendu a aussi rencontré un test PvE sensible à sa fenêtre de temps ; la suite complète relancée a réussi. Ces résultats ne constituent pas une mesure de charge multijoueur.

## Copie de test

Répertoire privé : `%USERPROFILE%/Documents/Codex/2026-12-11/group-dungeons-validation`.

- Sauvegardes copiées depuis la précédente copie isolée, sans écriture dans le serveur hébergé.
- Activité locale **Dungeon 6**, cible de deux joueurs, entrée **Crypte1 (16, 19)**. La case et les huit cases adjacentes sont libres d'attributs bloquants. Les conditions et récompenses du donjon existant sont conservées.
- Les paramètres et sauvegardes du client sont indépendants. Pour limiter l'espace disque, les médias immuables partagent leur stockage uniquement avec une ancienne copie privée ; les neuf médias du matchmaking ont leurs propres copies.
- Client normal compilé dans le dossier privé ; bibliothèques de rendu logiciel présentes uniquement dans ce dossier pour ce poste de test.
- La branche et l'installation Intel HD 3000, le client normal installé et CURRENT CLIENT & EDITOR ne sont pas modifiés.
- Preuves détaillées et rendus dans `validation-local/group-dungeons`, `validation-local/matchmaking-ui` et le sous-dossier privé `evidence`. Les bases et données privées sont exclues de Git.

## Validation connectée et contrôles restants

Le départ en donjon avec deux comptes a été confirmé par Nicolas après la recette sur la copie isolée. Cette confirmation porte sur le départ à deux ; elle ne vaut pas validation de tous les scénarios ci-dessous ni de l'écoute des sons.

La validation automatique utilise le vrai runtime serveur et la vraie téléportation, mais des participants de test sans clients réseau connectés. La recette de référence est conservée pour les contrôles complémentaires en jeu :

1. Connecter deux personnages sur le serveur local, au moins niveau 5, hors combat et dans le monde public.
2. Ouvrir **Lobby → Trouver une aventure**, choisir **Dungeon 6**, rechercher séparément puis vérifier que chacun reçoit la proposition et le son associé.
3. Confirmer avec un seul personnage : aucun départ. Confirmer avec l'autre : vérifier l'arrivée commune et les objectifs du donjon.
4. Refaire une proposition avec refus puis expiration ; vérifier le retour en recherche attendu et les sons.
5. Dans une tentative active, déconnecter/reconnecter un membre ; vérifier sa position, le groupe et le maintien des objectifs.
6. Abandonner avec un seul membre ; vérifier sa sortie et le maintien de l'autre. Terminer avec le membre restant, ouvrir le coffre et vérifier une seule attribution des récompenses.

L'écoute des sons, le refus, l'expiration, la reconnexion, l'abandon individuel et les récompenses restent à confirmer en session connectée. L'activation en production n'est pas effectuée. La publication de la branche et l'ouverture d'une PR sont autorisées ; la fusion reste une étape distincte.
