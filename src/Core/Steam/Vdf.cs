using System.Text;

namespace PcSwitch.Core.Steam;

/// <summary>
/// Un élément des fichiers de Steam : « "nom" "valeur" » ou « "nom" { … } ». Les noms ne tiennent pas compte des majuscules.
/// </summary>
public sealed class VdfNode(string name, string? value)
{
    private const int MaxDepth = 32;

    public string Name { get; } = name;
    public string? Value { get; } = value;
    public List<VdfNode> Children { get; } = [];

    public VdfNode? this[string name] => Children.Find(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Lit un fichier entier. Le résultat contient les éléments du premier niveau.</summary>
    /// <exception cref="FormatException">Fichier abîmé ou d'un autre format.</exception>
    public static VdfNode Parse(string text)
    {
        var root = new VdfNode("", null);
        int position = 0;
        ReadChildren(text, ref position, root, 0);
        return root;
    }

    private static void ReadChildren(string text, ref int position, VdfNode parent, int depth)
    {
        if (depth > MaxDepth) throw new FormatException("Trop de niveaux.");
        while (true)
        {
            string? name = ReadToken(text, ref position, out bool quoted);
            if (name is null)
            {
                if (depth > 0) throw new FormatException("Accolade manquante.");
                return;
            }
            if (!quoted && name == "}")
            {
                if (depth == 0) throw new FormatException("Accolade en trop.");
                return;
            }
            if (!quoted && name == "{") throw new FormatException("Nom manquant.");
            string value = ReadToken(text, ref position, out quoted) ?? throw new FormatException("Valeur manquante.");
            if (!quoted && value == "}") throw new FormatException("Valeur manquante.");
            if (!quoted && value == "{")
            {
                var node = new VdfNode(name, null);
                ReadChildren(text, ref position, node, depth + 1);
                parent.Children.Add(node);
            }
            else
            {
                parent.Children.Add(new VdfNode(name, value));
            }
        }
    }

    private static string? ReadToken(string text, ref int position, out bool quoted)
    {
        quoted = false;
        while (true)
        {
            while (position < text.Length && (char.IsWhiteSpace(text[position]) || text[position] == '\uFEFF')) position++;
            if (position >= text.Length) return null;
            // « // commentaire » et « [$WIN32] » : sans intérêt ici.
            char end = text[position] == '/' && position + 1 < text.Length && text[position + 1] == '/' ? '\n' : text[position] == '[' ? ']' : '\0';
            if (end == '\0') break;
            int close = text.IndexOf(end, position);
            position = close < 0 ? text.Length : close + 1;
        }
        if (text[position] is '{' or '}') return text[position++].ToString();
        var token = new StringBuilder();
        if (text[position] == '"')
        {
            quoted = true;
            for (position++; position < text.Length; position++)
            {
                char c = text[position];
                if (c == '"')
                {
                    position++;
                    return token.ToString();
                }
                if (c == '\\' && position + 1 < text.Length)
                {
                    char next = text[++position];
                    token.Append(next switch { 'n' => '\n', 't' => '\t', _ => next });
                    continue;
                }
                token.Append(c);
            }
            throw new FormatException("Guillemet manquant.");
        }
        while (position < text.Length && !char.IsWhiteSpace(text[position]) && text[position] is not ('{' or '}' or '"')) token.Append(text[position++]);
        return token.ToString();
    }
}
