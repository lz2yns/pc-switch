# PC Switch

Application Windows qui copie le contenu d'un ancien PC vers un nouveau, par le réseau de la maison, sans Internet ni compte.

- Pour s'en servir : [docs/Guide PC Switch.pdf](docs/Guide%20PC%20Switch.pdf) (une page).
- Ce qu'elle ne fait pas, ou n'a pas prouvé : [docs/Limites connues.md](docs/Limites%20connues.md).

## Fabriquer le .exe

Il faut le SDK .NET 10 pour Windows x64. Depuis ce dossier :

```powershell
dotnet publish src/App -c Release -o livraison
```

Résultat : `livraison/PC Switch.exe`, un seul fichier d'environ 140 Mo, à copier tel quel sur les deux PC.
Windows 10 22H2 ou Windows 11, 64 bits. Rien à installer.

Si `dotnet` n'est pas reconnu alors que le SDK est dans votre dossier personnel :

```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" publish src/App -c Release -o livraison
```

## Lancer les tests

```powershell
dotnet run --project tests/Tests -c Release
```

Tout se passe dans le dossier temporaire et sur `127.0.0.1` : aucun fichier personnel, réglage ou logiciel du PC n'est touché.
Les fenêtres de test s'ouvrent hors de l'écran. Prévoir quelques Go libres.

## Essayer sans risque sur un seul PC

Deux fenêtres, deux dossiers d'essai qui remplacent les dossiers personnels :

```powershell
Start-Process "livraison\PC Switch.exe" "--essai C:\Essai\ANCIEN-PC 24000 clair"
```

```powershell
Start-Process "livraison\PC Switch.exe" "--essai C:\Essai\NOUVEAU-PC 24000 clair"
```

Placez d'abord des fichiers dans `C:\Essai\ANCIEN-PC\profil\Documents`. Le port (24000) doit être le même des deux côtés.
Dans ce mode, aucun logiciel n'est installé et le pare-feu n'est pas modifié. Seule la liste des logiciels vient du vrai PC.

Pour fabriquer beaucoup de fichiers (ici 50 000 petits et un de 10 Go), puis comparer deux dossiers :

```powershell
dotnet run --project tests/TestHost -c Release -- generer C:\Essai\ANCIEN-PC\profil\Documents 50000 10
```

```powershell
dotnet run --project tests/TestHost -c Release -- comparer C:\Essai\ANCIEN-PC\profil\Documents C:\Essai\NOUVEAU-PC\profil\Documents
```

## Organisation du code

| Dossier | Contenu |
|---|---|
| `src/Core` | Analyse, choix, moteur de copie, journal SQLite, rapport, Steam, favoris, fond d'écran, liste des logiciels |
| `src/Network` | Découverte, association, liaison chiffrée, sessions des deux PC, pare-feu |
| `src/App` | Interface WPF (MVVM) : `ViewModels`, `Views`, `Themes` |
| `tests/Tests` | Tests unitaires et de bout en bout |
| `tests/TestHost` | Programme sans fenêtre pour les tests à deux processus, générateur et comparateur |
| `tests/Captures` | Photographie chaque écran dans une image, pour vérifier l'interface |
| `tools/espaces.py` | Pose les espaces insécables du français dans les textes |

## Choix techniques à connaître

- **Le nouveau PC mène la copie.** Il tient le journal et demande ce qui lui manque. L'ancien n'ouvre ses fichiers qu'en lecture.
- **Un fichier n'est déclaré copié** qu'après avoir été relu sur le disque du nouveau PC et comparé à son empreinte SHA-256, puis renommé sans jamais écraser.
- **TLS 1.3 passe par BouncyCastle** sur les deux PC, car Windows 10 ne sait pas le faire lui-même.
- **Le code à 6 chiffres** sert à J-PAKE, lié aux empreintes des deux certificats temporaires : un intrus placé entre les PC est refusé.
- **La clé de reprise** est protégée par DPAPI, dans `%LOCALAPPDATA%\PC Switch`, et effacée à la fin.
- **winget est la seule partie qui utilise Internet**, pour réinstaller les logiciels cochés.
