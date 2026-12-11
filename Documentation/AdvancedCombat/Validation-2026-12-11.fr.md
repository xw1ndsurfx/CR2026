# Combat PvE avancé — validation du 11 décembre 2026

Branche de revue `codex/advanced-pve-validation`, depuis `main` après la PR 285 (`f87e977e6`). Publication demandée par Nicolas après sa validation en jeu ; la fusion dans `main` reste une étape distincte. Le client Intel HD 3000 reste sur sa branche séparée ; les installations du client normal et de l'éditeur ne sont pas remplacées.

## Correctifs

- Refuser une direction d'esquive invalide avant de consulter les collisions. Une esquive refusée, notamment à bord d'un navire, ne dépense pas d'endurance et n'accorde pas de protection.
- Limiter les fenêtres d'esquive, parade et riposte au contexte où elles ont été préparées. Un changement de carte ou d'instance, la mort ou une activité incompatible les invalide ; une nouvelle parade ailleurs ne réactive pas une ancienne protection.
- Réserver la consommation d'une riposte à une attaque de mêlée native contre une cible non invulnérable. Un projectile ou une attaque à distance ne consomme plus cette fenêtre.
- Placer le panneau d'endurance au-dessus de la barre d'actions visible et appliquer les mêmes règles de masquage que les compétences d'armes pendant les fenêtres et mini-jeux.
- Afficher les touches réellement configurées dans les indications du tutoriel, avec textes EN/FR/ES.
- Inclure les huit WAV existants dans les sorties du client et de l'éditeur ainsi que dans les neuf manifestes de livraison. Aucun nouveau fichier sonore redondant n'est créé.

## Résultats automatisés

| Contrôle | Résultat |
| --- | --- |
| Règles partagées de combat et tutoriel | 42 réussies |
| Suite serveur | 856 réussies |
| Dont nouveaux scénarios natifs de combat | 17 réussis |
| Suite client | 359 réussies, 6 essais graphiques ignorés |
| Aperçus de l'interface | 36 rendus EN/FR/ES, de 800×600 à 1920×1080 |
| Sons source | 8 WAV PCM valides, non silencieux, sans saturation numérique |
| Livraison des sons | 24 fichiers identiques aux sources : client, éditeur et client privé |
| Compilations Release | Client, serveur et éditeur : aucune erreur |

Les scénarios natifs couvrent les directions invalides, collisions, navires, options désactivées, mort, coût unique de l'esquive, fenêtre de parade unique, cible de riposte, attaques à distance, changements de carte/instance et une zone de boss figée. Sortir de cette zone évite les dégâts ; un joueur d'une autre instance n'est pas touché ; le même impact ne frappe pas deux fois.

Les images proviennent des contrôles Gwen réels avec un moteur de rendu logiciel de test. Elles ne prouvent pas le rendu GPU, le placement dans une session connectée ou la synchronisation visuelle des zones au sol. Les touches personnalisées sont vérifiées séparément par les tests du client.

## Copie isolée

La sauvegarde locale de pêche du 25 novembre est copiée dans un nouveau dossier privé daté du 11 décembre. Les deux options de combat avancé sont activées uniquement dans cette copie. Le serveur écoute exclusivement `127.0.0.1:61859` ; l'API, le serveur de mises à jour, l'ouverture automatique de ports et la vérification publique du port sont désactivés.

Deux démarrages suivis d'arrêts propres ont réussi, avec code de sortie zéro et `HasErrors=False`. Les sept bases SQLite passent `PRAGMA integrity_check` après chaque arrêt. Les colonnes et migrations des zones annoncées, de la rage, des combos de boss et des avertissements de sorts sont présentes. Un premier lancement sous accès restreint a échoué lors de la lecture des informations Windows ; les deux essais suivants ont été exécutés avec l'accès local nécessaire.

Les preuves privées restent sous `2026-12-11/advanced-combat-validation/evidence` dans le dossier de travail Codex. Les sauvegardes et données de comptes ne sont pas ajoutées au dépôt.

Un client normal compilé depuis cette branche est préparé dans le sous-dossier privé `client`, avec mise à jour automatique désactivée. Son premier démarrage s'est arrêté faute de prise en charge OpenGL des framebuffer objects. Le rendu logiciel de l'ancienne copie isolée a été copié uniquement dans ce dossier privé pour permettre la suite des essais ; ce contournement ne valide pas les performances du GPU et ne modifie pas le profil Intel HD 3000.

Cette relance ouvre une fenêtre de jeu et établit la connexion réseau avec le serveur privé. La capture de cette fenêtre échoue toutefois deux fois avec `window capture timed out: timed out waiting on channel`. La validation en jeu repose sur le retour de l'utilisateur ci-dessous, et non sur les seuls journaux de connexion.

## Recette en jeu confirmée par l'utilisateur

Le 11 décembre 2026, Nicolas confirme « tout est testé » et demande de passer à l'étape suivante. La recette fonctionnelle en jeu de cette copie isolée est donc validée par l'utilisateur, en complément des contrôles automatisés ci-dessus. Les scénarios proposés couvraient esquive, parade, riposte, combo, zones de boss, avertissement de sort, interface, touches personnalisées et sons.

Cette confirmation n'étend pas la validation technique à une migration MySQL, aux performances sous charge ou au profil Intel HD 3000, conservé séparément.

Reproduction automatique : `scripts/Verify-AdvancedCombat.ps1`. Les aperçus sont décrits dans `Utilities/AdvancedCombatUiTests/README.md` et les contrôles des médias dans `scripts/advanced-combat/verify_assets.py`.
