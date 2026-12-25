using System.Security.Cryptography;
using System.Text.Json;

namespace PcSwitch.Core.Platform;

/// <summary>
/// Petit fichier chiffré par Windows (DPAPI) : lisible seulement par ce compte utilisateur, sur ce PC.
/// </summary>
public static class ProtectedFile
{
    private const int Tries = 12;
    private static readonly byte[] Purpose = "PC Switch - association v1"u8.ToArray();

    /// <summary>
    /// Un antivirus ou une sauvegarde peut tenir le fichier un instant. Sans cette patience, une association
    /// parfaitement valable passerait pour perdue et le transfert ne pourrait pas reprendre.
    /// </summary>
    private static T Patiently<T>(Func<T> work)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return work();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < Tries)
            {
                Thread.Sleep(20 * attempt);
            }
        }
    }

    public static void Save<T>(string file, T value)
    {
        byte[] clear = JsonSerializer.SerializeToUtf8Bytes(value);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            string temporary = file + ".nouveau";
            File.WriteAllBytes(temporary, ProtectedData.Protect(clear, Purpose, DataProtectionScope.CurrentUser));
            // Remplacement en une fois : une coupure laisse l'ancien contenu ou le nouveau, jamais un mélange.
            Patiently(() =>
            {
                File.Move(temporary, file, overwrite: true);
                return true;
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    /// <summary>Null si le fichier n'existe pas, est abîmé, ou vient d'un autre compte.</summary>
    public static T? Load<T>(string file) where T : class
    {
        if (!File.Exists(file)) return null;
        try
        {
            byte[] clear = ProtectedData.Unprotect(Patiently(() => File.ReadAllBytes(file)), Purpose, DataProtectionScope.CurrentUser);
            try
            {
                return JsonSerializer.Deserialize<T>(clear);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clear);
            }
        }
        catch (Exception e) when (e is CryptographicException or JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Write("Association enregistrée illisible", e);
            return null;
        }
    }

    public static void Delete(string file)
    {
        foreach (string path in new[] { file, file + ".nouveau" })
            if (File.Exists(path)) File.Delete(path);
    }
}
