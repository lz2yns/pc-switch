"""Pose les espaces insécables de la typographie française dans les textes affichés.

Avant ? ! : ; et à l'intérieur des guillemets « », l'espace doit être insécable, sinon le signe peut se retrouver
seul en début de ligne. Usage : python tools/espaces.py            (corrige)
                                python tools/espaces.py --verifier  (signale seulement, code 1 s'il en reste)
"""
import pathlib, re, sys

RACINE = pathlib.Path(__file__).resolve().parent.parent
INSECABLE = "\u00a0"
# Une adresse, une heure ou du code (« a ? b : c ») n'ont pas à être touchés : on ne regarde que les textes.
CS = ["src/App/ViewModels", "src/App/Program.cs", "src/App/App.xaml.cs", "src/App/MainWindow.xaml.cs", "src/App/Services/Desktop.cs", "src/Core/Reason.cs", "src/Core/Fr.cs",
      "src/Core/Report", "src/Core/Scan/SourceCatalog.cs", "src/Core/Extras", "src/Core/Software"]


def corrige(texte: str) -> str:
    texte = re.sub(r"« ", "«" + INSECABLE, texte)
    texte = re.sub(r" »", INSECABLE + "»", texte)
    return re.sub(r"(?<=[^\s{(]) (?=[?!:;](?:\s|$|<|&|\"))", INSECABLE, texte)


def corrige_chaine(m: re.Match) -> str:
    prefixe, contenu = m.group(1), m.group(2)
    if "$" not in prefixe:
        return f'{prefixe}"{corrige(contenu)}"'
    # Chaîne interpolée : ne pas toucher au code entre accolades.
    morceaux, sortie, profondeur, debut = [], "", 0, 0
    for i, c in enumerate(contenu):
        if c == "{":
            if profondeur == 0:
                sortie += corrige(contenu[debut:i]); debut = i
            profondeur += 1
        elif c == "}" and profondeur:
            profondeur -= 1
            if profondeur == 0:
                sortie += contenu[debut:i + 1]; debut = i + 1
    return f'{prefixe}"{sortie + (corrige(contenu[debut:]) if profondeur == 0 else contenu[debut:])}"'


def corrige_cs(source: str) -> str:
    lignes = []
    for ligne in source.split("\n"):
        nu = ligne.lstrip()
        if nu.startswith("//") or nu.startswith("///") or "Log.Write(" in ligne:
            lignes.append(ligne)
            continue
        # Chaînes simples ou interpolées, y compris celles dont une accolade contient elle-même des guillemets.
        lignes.append(re.sub(r'((?<![\w"])[$@]*)"((?:[^"\\{]|\\.|\{(?:[^{}"]|"[^"]*")*\}|\{)*)"', corrige_chaine, ligne))
    return "\n".join(lignes)


def corrige_xaml(source: str) -> str:
    def attribut(m):
        return m.group(0) if m.group(2).startswith("{") else f'{m.group(1)}"{corrige(m.group(2))}"'
    source = re.sub(r'(\b(?:Text|Content|Title|Lead|ToolTip|AutomationProperties\.\w+|Value)=)"([^"]*)"', attribut, source)
    return source


def fichiers():
    for f in sorted((RACINE / "src/App").rglob("*.xaml")):
        yield f, corrige_xaml
    for chemin in CS:
        p = RACINE / chemin
        for f in ([p] if p.is_file() else sorted(p.rglob("*.cs")) if p.exists() else []):
            yield f, corrige_cs


reste = 0
for fichier, correcteur in fichiers():
    avant = fichier.read_text(encoding="utf-8")
    apres = correcteur(avant)
    if avant == apres:
        continue
    reste += 1
    if "--verifier" in sys.argv:
        for a, b in zip(avant.split("\n"), apres.split("\n")):
            if a != b:
                print(f"{fichier.relative_to(RACINE)} : {a.strip()[:140]}")
    else:
        fichier.write_text(apres, encoding="utf-8", newline="\n")
        print("corrigé :", fichier.relative_to(RACINE))
if "--verifier" in sys.argv and reste:
    sys.exit(1)
