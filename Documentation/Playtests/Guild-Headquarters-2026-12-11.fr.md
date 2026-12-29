# Quartier général de guilde — validation du 11 décembre 2026

Travail local sur `codex/guild-headquarters-validation`, depuis `main` après la PR 289 (`db9f8887757a4d53b10908d00bbcff88c0ea1bff`). La recette connectée avec un membre et un visiteur reste à effectuer. Les tests automatisés ne valent pas validation multijoueur en production.

## Correctifs

- La limitation des requêtes s'applique séparément à chaque action. Ouvrir le QG ou tenter une invitation ne bloque plus une réponse immédiate à une invitation. Les répétitions d'une même action restent limitées.
- Les requêtes d'une session remplacée sont ignorées. Ses mises à jour, sa sortie et sa déconnexion ne suppriment plus la visite de la nouvelle connexion. Une ancienne admission est toutefois nettoyée pour permettre de rentrer à nouveau.
- Les révocations et le nettoyage après échec de sauvegarde ciblent l'admission concernée, pas seulement l'identifiant du personnage.
- Si le déplacement vers le nouveau palier échoue, le joueur est renvoyé vers son point de retour au lieu de conserver un état de visite incohérent.
- L'aide de la fenêtre suit les changements membre/visiteur, entrée/sortie et activation/désactivation. La confirmation de dépense est annulée lorsque les permissions, le palier proposé ou le contexte changent. Le défilement repart en haut pour une autre guilde.

## GFX et audio

Le pack existant est conservé : six PNG, huit WAV et un thème OGG. Le contrôle vérifie l'intégrité des PNG, le décodage audio, l'absence de saturation et la continuité des boucles. Les 15 fichiers du client et de l'éditeur privés correspondent aux fichiers du dépôt par SHA-256. Aucun média de remplacement n'était nécessaire. L'écoute en situation reste dans la recette connectée.

## Vérifications

- **905 tests serveur réussis**, dont **30 pour le QG** : invitations nominatives, expiration, droits de l'hôte, accès privé par instance, refus du coffre aux visiteurs, anciennes sessions, retour après redémarrage, achat et sauvegarde transactionnelle, échec d'écriture et rechargement SQLite. Trois contrôles conditionnels des anciennes ressources installées ne sont pas revendiqués comme exécutés.
- Neuf parcours de l'interface : EN/FR/ES à 640×480, 1280×720 et 1920×1080. Vingt-sept rendus logiciels couvrent membre, visiteur et système désactivé. Les vrais contrôles Gwen sont utilisés avec des surfaces et polices de test ; ce ne sont pas des captures du client GPU.
- Éditeur : trois langues, choix des cartes et médias, ressources manquantes conservées, ordre/identifiants stables des paliers, révisions et accusé de sauvegarde.
- Compilation Release du serveur Core et du client normal. Les avertissements existants restent présents.
- Deux démarrages complets et arrêts propres du serveur local, limité à la boucle locale. Les sept bases SQLite restent valides après chaque arrêt ; ces cycles n'incluent pas encore une amélioration jouée à plusieurs.
- Un test naval d'animation dépendait d'une présence d'équipage de 1,5 seconde en temps réel, sans boucle de renouvellement. Sa simulation est maintenue présente pendant le test ; aucune règle de jeu navale n'est modifiée.

## Copie isolée

La copie `guild-headquarters-validation` utilise `127.0.0.1:61863`. Ses bases SQLite et configurations sont indépendantes. L'API, la mise à jour automatique et l'ouverture de ports sont désactivées. Les invasions et boss programmés restent désactivés pour la recette.

La source ne contenait pas de configuration de QG. Deux duplications dédiées de la carte **House Guild** servent de salles d'essai, sans connexion entrante/sortante, événement ni apparition de PNJ. Les cartes d'origine sont conservées. L'entrée (15, 16) et le coffre (11, 12) sont praticables.

| Palier de test | Coût | Capacité du coffre |
| --- | --- | --- |
| Pavillon | Gratuit | Capacité existante |
| Manoir | 25 Aureons du coffre de guilde | Au moins 80 cases |

Seul le rang 0 gère le QG et invite. Les invitations durent deux minutes ; les visites sont limitées à cinq minutes pour la recette. Les comptes et progressions copiés sont conservés. Les définitions et bases privées ne sont pas ajoutées au dépôt.

## Recette connectée restante

La tentative de lancement du client normal sur cette machine a provoqué une forte charge processeur et des délais de capture, avec une alerte de sécurité Windows. Le serveur a été arrêté proprement et seul le client de test a été fermé. Aucun accès au QG connecté n'est revendiqué. La dernière passe de tests est exécutée sans ce client ; le poste doit être disponible et l'alerte traitée manuellement avant de reprendre la recette.

1. Un membre entre, ouvre le coffre à proximité et revient au lieu de départ ; un membre d'une autre guilde ne le voit pas dans sa propre instance.
2. Un personnage extérieur à la guilde accepte/refuse une invitation. Il ne peut ni ouvrir le coffre, ni améliorer le QG, ni inviter quelqu'un.
3. Expiration, révocation et déconnexion de l'hôte renvoient le visiteur hors du QG. Après reconnexion ou redémarrage, une visite doit être réautorisée.
4. Dépôt de 25 Aureons, confirmation d'amélioration et déplacement des occupants vers le Manoir. Le coût n'est prélevé qu'une fois ; le palier et le coffre persistent après redémarrage.
5. Vérification visuelle native et écoute de la musique, de l'ambiance, des invitations, entrées/sorties, accès au coffre et amélioration ; arrêt de l'ambiance en quittant le QG.

Le client normal installé et `CURRENT CLIENT & EDITOR` ne sont pas remplacés. La branche privée et l'installation Intel HD 3000 restent séparées et inchangées.
