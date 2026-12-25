using System.Runtime.InteropServices;
using Microsoft.Win32;
using PcSwitch.Core.IO;
using PcSwitch.Core.Scan;

namespace PcSwitch.Core.Extras;

/// <summary>Façon d'afficher l'image, avec les valeurs que Windows utilise lui-même.</summary>
/// <param name="Style">« 10 » remplir, « 6 » ajuster, « 2 » étirer, « 0 » centrer, « 22 » étendre.</param>
/// <param name="IsTiled">Image répétée en mosaïque.</param>
public sealed record WallpaperStyle(string Style, bool IsTiled)
{
    public static readonly WallpaperStyle Fill = new("10", false);

    /// <summary>Valeur reçue de l'autre PC : seules celles que Windows connaît sont acceptées.</summary>
    public WallpaperStyle Checked() => Style is "0" or "2" or "6" or "10" or "22" ? this : Fill;
}

public interface IWallpaper
{
    /// <summary>L'image affichée en ce moment, ou null s'il n'y en a pas (couleur unie).</summary>
    (string File, WallpaperStyle Style)? Read();

    /// <summary>Met cette image en fond d'écran. Faux si Windows refuse.</summary>
    bool Apply(string file, WallpaperStyle style);
}

/// <summary>Le vrai fond d'écran de Windows.</summary>
public sealed partial class WindowsWallpaper(IKnownFolders folders) : IWallpaper
{
    private const uint GetDeskWallpaper = 0x73, SetDeskWallpaper = 0x14, SaveAndTellAll = 1 | 2;
    private const string Desktop = @"HKEY_CURRENT_USER\Control Panel\Desktop";

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SystemParametersInfo(uint action, uint size, char* text, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint action, uint unused, string text, uint flags);

    public (string File, WallpaperStyle Style)? Read()
    {
        if (ReadPath() is not { Length: > 0 } original) return null; // Couleur unie.
        var style = new WallpaperStyle(Registry.GetValue(Desktop, "WallpaperStyle", null) as string ?? "10", Registry.GetValue(Desktop, "TileWallpaper", null) as string == "1").Checked();
        // L'image d'origine a pu être déplacée ou rester en ligne : Windows en garde toujours sa propre copie.
        string copy = Path.Combine(folders.Find(KnownFolder.RoamingAppData) ?? "", @"Microsoft\Windows\Themes\TranscodedWallpaper");
        foreach (string file in new[] { original, copy })
            if (File.Exists(LongPath.Extend(file)) && !FileAttributesEx.IsOnlineOnly((uint)File.GetAttributes(LongPath.Extend(file)))) return (file, style);
        return null;
    }

    private static unsafe string? ReadPath()
    {
        const int size = 1024;
        char* text = stackalloc char[size];
        *text = '\0';
        return SystemParametersInfo(GetDeskWallpaper, size, text, 0) ? new string(text) : null;
    }

    public bool Apply(string file, WallpaperStyle style)
    {
        try
        {
            Registry.SetValue(Desktop, "WallpaperStyle", style.Style);
            Registry.SetValue(Desktop, "TileWallpaper", style.IsTiled ? "1" : "0");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Write("Affichage du fond d'écran", e);
        }
        if (SystemParametersInfo(SetDeskWallpaper, 0, LongPath.Strip(file), SaveAndTellAll)) return true;
        Log.Write("Fond d'écran refusé par Windows", new System.ComponentModel.Win32Exception());
        return false;
    }
}

/// <summary>Fond d'écran d'un dossier d'essai : « fond.jpg » ou « fond.png ». Celui de ce PC n'est ni lu ni changé.</summary>
public sealed class WallpaperInFolder(string folder) : IWallpaper
{
    public string? Applied { get; private set; }

    public (string File, WallpaperStyle Style)? Read() =>
        new[] { "fond.jpg", "fond.png" }.Select(n => Path.Combine(folder, n)).FirstOrDefault(File.Exists) is { } file ? (file, WallpaperStyle.Fill) : null;

    public bool Apply(string file, WallpaperStyle style)
    {
        Applied = file;
        Log.Write("Essai : le fond d'écran de ce PC n'est pas changé.");
        return true;
    }
}

public static class WallpaperFile
{
    private const long MaxSize = 200 * 1024 * 1024;

    /// <summary>Copie l'image dans un dossier vidé au préalable, avec une extension qui correspond à son contenu. Faux si ce n'est pas une image connue.</summary>
    public static bool Save(string image, string target)
    {
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        using var source = new FileStream(LongPath.Extend(image), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> start = stackalloc byte[16];
        int read = source.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
        if (source.Length > MaxSize || ExtensionOf(start[..read]) is not { } extension) return false;
        Directory.CreateDirectory(target);
        string name = Path.GetFileNameWithoutExtension(image);
        if (name.Equals("TranscodedWallpaper", StringComparison.OrdinalIgnoreCase) || !PathGuard.TryValidate(name, out name, out _)) name = "Fond d'écran";
        source.Position = 0;
        using var copy = new FileStream(Path.Combine(target, name + extension), FileMode.CreateNew, FileAccess.Write);
        source.CopyTo(copy);
        return true;
    }

    private static string? ExtensionOf(ReadOnlySpan<byte> start) =>
        start.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? ".jpg"
        : start.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47]) ? ".png"
        : start.StartsWith("BM"u8) ? ".bmp"
        : start.StartsWith("GIF8"u8) ? ".gif"
        : start.StartsWith((ReadOnlySpan<byte>)[0x49, 0x49, 0x2A, 0]) || start.StartsWith((ReadOnlySpan<byte>)[0x4D, 0x4D, 0, 0x2A]) ? ".tif"
        : start.Length >= 12 && start.StartsWith("RIFF"u8) && start[8..12].SequenceEqual("WEBP"u8) ? ".webp"
        : start.Length >= 12 && start[4..8].SequenceEqual("ftyp"u8) ? ".heic"
        : null;
}
