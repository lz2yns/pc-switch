# Limites connues

## Pas encore essayé pour de vrai

- **Deux PC physiques, un vrai câble, un vrai Wi-Fi.** Tous les essais ont eu lieu sur un seul PC, avec deux fenêtres reliées par le vrai chiffrement. Les réseaux capricieux (Wi-Fi figé jusqu'à 20 secondes, coupures nettes, changement d'adresse) y ont été imités, pas vécus.
- **Windows 10.** Le code évite tout ce qui n'y existe pas, mais il n'y a jamais été lancé.
- **La demande d'autorisation du pare-feu**, une vraie installation par winget, un vrai changement de fond d'écran et une vraie clé USB. Ils ont été simulés, pour ne rien modifier sur le PC de développement.
- **400 Go.** Le plus gros essai complet porte sur 50 032 fichiers et 10,6 Go, sur un seul PC. Les durées du guide sont des estimations.
- **Une vraie coupure de courant ou un vrai redémarrage de Windows** pendant la copie. L'arrêt brutal de l'application, la perte de la liaison et la fermeture demandée par Windows ont été essayés. La coupure de courant a été simulée en abîmant des fichiers déjà copiés.

## Alertes de Windows

- Le programme n'est pas signé : SmartScreen avertit, et l'autorisation affiche « Éditeur inconnu ».
- Sur certains PC neufs, le « Contrôle intelligent des applications » de Windows 11 peut bloquer PC Switch. Microsoft ne prévoit pas d'exception pour une seule application : il faut signer le programme, ou désactiver cette protection. Ce cas n'a pas pu être essayé.
- Un pare-feu d'une autre marque (antivirus payant) n'est pas réglé par PC Switch. Il faut l'y autoriser à la main.

## Ce qui n'est pas copié

- Les programmes installés et leurs réglages (dossier AppData) : profils de messagerie, certaines sauvegardes de jeux, extensions.
- Les mots de passe des navigateurs. Les favoris arrivent sous forme de fichiers à importer.
- Les jeux d'autres boutiques que Steam.
- Les fichiers OneDrive « en ligne uniquement » et le contenu des liens et jonctions : ils sont listés dans le rapport.
- Les fichiers techniques ou temporaires (`*.tmp`, `~$…`, `desktop.ini`, `Thumbs.db`) : listés aussi.
- Les fichiers dont le nom contient un emoji abîmé : listés en erreur.
- Les informations cachées NTFS (flux secondaires) et les droits d'accès particuliers.
- Un fichier chiffré par Windows (EFS) arrive déchiffré sur le nouveau PC.

## Comportements à connaître

- Un dossier qui existait déjà sur le nouveau PC garde ses propres dates.
- Windows peut mettre à jour la date de *dernier accès* des fichiers lus sur l'ancien PC. Contenus, noms et autres dates ne changent pas.
- Après une coupure de courant, les fichiers copiés pendant les 5 dernières minutes sont relus avant de continuer. Mesuré : une minute pour 50 000 petits fichiers. Un très gros fichier commencé est relu aussi, ce qui peut prendre quelques minutes. Si seule l'application s'est arrêtée, la reprise est presque immédiate.
- Si l'on refait un transfert entier, les fichiers déjà présents sont comptés dans la place demandée, puis ignorés.
- Un dossier illisible pendant l'analyse ne peut pas être réessayé seul : il faut refaire l'analyse.
- L'autorisation du pare-feu reste en place tant qu'un transfert interrompu n'est ni repris ni arrêté.
- Un jeu Steam dont un fichier est en erreur peut s'afficher comme installé. Dans Steam, « Vérifier l'intégrité des fichiers » le répare.
- Un jeu placé sur un disque que Steam ne connaît pas doit être ajouté dans Steam, Paramètres, Stockage.
- Sans winget sur l'ancien PC, tous les logiciels sont à réinstaller à la main.
- Restent après usage : la copie de PC Switch sur le Bureau, son journal technique (`%LOCALAPPDATA%\PC Switch`) et ses fichiers de démarrage (`%TEMP%\.net\PC Switch`).
