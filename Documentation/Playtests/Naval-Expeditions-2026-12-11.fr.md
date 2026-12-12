# Expéditions navales — validation du 11 décembre 2026

Correctifs préparés sur `codex/naval-expeditions-validation`, depuis `main` après la PR 288 (`c82cf10771c0593b30728ca3779554214874b02c`). La recette connectée à deux comptes reste à terminer ; l'autorisation de fusion ne constitue pas une validation de cet essai.

## Correctifs

- Ouvrir le suivi ne bloque plus un clic rapide sur **Prêt**, **Partir ensemble** ou **Abandonner**. Les répétitions de chaque action restent limitées côté serveur.
- Les requêtes et la déconnexion tardive d'une ancienne session ne peuvent plus abandonner l'expédition ou démarrer un délai d'absence pour la nouvelle connexion.
- Le reçu affiche l'EXP Navigation réellement accordée, y compris près du plafond. Une sauvegarde refusée annule la récompense ; une reprise après échec d'écriture du journal ne redonne ni objet ni EXP.
- Le compte à rebours disparaît à la fin. Les anciens messages d'erreur sont remplacés au changement d'étape ; le défilement est conservé lors des mises à jour du groupe et réinitialisé au changement de parcours.

## GFX et sons

- Emblème original à deux navires, créé avec génération d'image et intégré à la fenêtre : `Intersect.Client/resources/gui/naval_expeditions_emblem_v1.png`.
- Sept sons originaux synthétisés, sans échantillons tiers : préparation, confirmation, départ, étape accomplie, réussite, échec et récompense. Sources reproductibles dans `Utilities/GenerateNavalExpeditionAudio.py` ; sorties dans `Intersect.Client/resources/sounds/naval_expeditions/`.
- PCM mono 16 bits, 44,1 kHz, débuts/fins atténués et crête maximale à 10 000/32 767. Les mises à jour périodiques et la réouverture du résultat ne rejouent pas les notifications.
- Les textes utilisent le catalogue naval EN/FR/ES existant. Les noms et descriptions de contenu restent soumis au catalogue de traduction du contenu.

## Vérifications effectuées

- **894 tests serveur réussis**, dont les cinq nouveaux cas de régression. La sélection navale préalable comptait **327 tests réussis**. Trois contrôles conditionnels portant sur d'anciennes ressources installées ne sont pas revendiqués comme exécutés.
- **9 parcours d'interface**, EN/FR/ES à 640×480, 1280×720 et 1920×1080 ; **36 rendus logiciels** des états préparation, actif, terminé et échec. Ils utilisent les vrais contrôles Gwen, avec des polices Windows de substitution, et ne remplacent pas une capture du client GPU.
- Déclenchement des sept sons vérifié par les transitions réelles de la fenêtre ; présence et format des fichiers contrôlés. L'écoute dans le client reste dans la recette manuelle.
- Contrôles de l'éditeur réussis : modes équipage/flotte, objets existants, changement de carte/cible, ordre des étapes, identifiants et sauvegarde de la section navigation, dans les trois langues.
- Compilation Release du serveur Core et du client normal réussie ; avertissements existants conservés.
- **Deux démarrages et arrêts propres** du serveur privé sur `127.0.0.1:61862`, écoute limitée à la boucle locale, sept bases SQLite valides après chaque arrêt. Ces cycles vérifient le démarrage et les bases, pas encore une expédition active reprise avec deux comptes.

## Copie isolée et recette restante

La copie privée `naval-expeditions-validation` contient ses propres bases/configurations, un client normal de test et un éditeur préparé. Elle provient de la copie de validation des événements mondiaux. Les invasions et boss programmés y restent désactivés.

Aucune expédition n'était définie dans la sauvegarde source. Deux parcours réservés à la recette ont été ajoutés sur la carte **Ocean** disposant d'un quai Q vérifié :

| Parcours | Participants | Objectifs | Récompense individuelle |
| --- | --- | --- | --- |
| Recette locale — équipage | 2–3, un navire | Zone (10, 10), rayon 5 ; retour (23, 1), rayon 6, navire arrêté près du quai | 25 EXP Navigation |
| Recette locale — flotte | 2–4, deux navires | Mêmes zones, présence des deux navires exigée | 25 EXP Navigation |

Durée : 15 minutes ; retour après déconnexion : 180 secondes. Ces définitions privées ne sont pas publiées avec le code et n'ajoutent aucun contenu à la production.

À effectuer en jeu :

1. Deux comptes : proposition, départ refusé tant que tous ne sont pas prêts, accord individuel et départ.
2. Un équipage puis deux navires : zone commune, attente d'un retardataire, retour au quai et récompenses individuelles.
3. Déconnexion/reconnexion d'un membre puis redémarrage avec une expédition active : même étape et mêmes navires, respect du délai, aucune récompense supplémentaire.
4. Victoire sur patrouille, abordage et assaut de monstre avec objectifs dédiés ; ces chemins sont couverts automatiquement, pas encore par cette recette connectée.
5. Vérification visuelle native et écoute des sons, fermeture sans abandon, abandon confirmé et récupération avec inventaire plein.

Le client normal installé et `CURRENT CLIENT & EDITOR` n'ont pas été remplacés. La branche et l'installation Intel HD 3000 restent séparées et inchangées.
