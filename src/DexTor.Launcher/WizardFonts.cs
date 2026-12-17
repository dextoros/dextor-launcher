using System.Drawing;
using System.Drawing.Text;
using System.Reflection;
using System.Runtime.InteropServices;

namespace DexTor.Launcher;

/// <summary>
/// Inter, the wizard's typeface, carried inside the launcher and loaded for this process only.
/// </summary>
/// <remarks>
/// Windows does not ship Inter. Each face is added twice: to a GDI+ collection, which gives
/// the <see cref="FontFamily"/> a <see cref="Font"/> is made from, and to GDI as a private
/// memory font, so <see cref="System.Windows.Forms.TextRenderer"/> and labels - which draw
/// through GDI and look the face up by name - find it too. Nothing is installed; when a face
/// cannot be loaded the design's fallback, Segoe UI, is used.
/// </remarks>
internal static partial class WizardFonts
{
    private static readonly PrivateFontCollection Collection = new();
    private static readonly Dictionary<int, FontFamily?> Families = Load();

    /// <summary>True when Inter was loaded; false means the Segoe UI fallback is in use.</summary>
    internal static bool InterLoaded => Families.Values.Any(family => family is not null);

    /// <summary>
    /// A font of <paramref name="pixels"/> design pixels - the design's own unit - at weight 400,
    /// 500 or 600. It is sized in points, so it grows with the display scale like the layout.
    /// </summary>
    /// <remarks>Every call returns a new font; the caller owns and may dispose it.</remarks>
    internal static Font Get(float pixels, int weight = 400)
    {
        // Device pixels of the wizard's own scale (WizardDesign.Scale), not points of the
        // display's: the scale is capped so the window fits small screens, and the text with it.
        var points = pixels * WizardDesign.Scale;
        if (ScriptFamilyName is { } script)
        {
            return new Font(script, points, weight >= 600 ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
        }

        if (Families.TryGetValue(Normalize(weight), out var family) && family is not null)
        {
            return new Font(family, points, FontStyle.Regular, GraphicsUnit.Pixel);
        }

        return weight >= 600
            ? new Font("Segoe UI Semibold", points, FontStyle.Regular, GraphicsUnit.Pixel)
            : new Font("Segoe UI", points, FontStyle.Regular, GraphicsUnit.Pixel);
    }

    /// <summary>The family for outlines (<see cref="System.Drawing.Drawing2D.GraphicsPath.AddString(string, FontFamily, int, float, PointF, StringFormat)"/>).</summary>
    internal static FontFamily Family(int weight = 600) => ScriptFamilyName is { } script ? new FontFamily(script) :
        Families.TryGetValue(Normalize(weight), out var family) && family is not null
            ? family
            : new FontFamily(weight >= 600 ? "Segoe UI Semibold" : "Segoe UI");

    /// <summary>
    /// The face for Chinese: Inter has no CJK glyphs, and the ones Windows substituted were
    /// placed at about half their width, so neighbours ran into each other. Microsoft YaHei UI
    /// ships with every Windows the launcher runs on and has Latin letters of its own.
    /// </summary>
    internal const string CjkFamilyName = "Microsoft YaHei UI";

    /// <summary>The Windows UI face for Japanese: kana and kanji, with Latin letters of its own.</summary>
    internal const string JapaneseFamilyName = "Yu Gothic UI";

    /// <summary>The Windows UI face for Korean: Hangul, with Latin letters of its own.</summary>
    internal const string KoreanFamilyName = "Malgun Gothic";

    /// <summary>The Windows UI face for Hindi: Devanagari, with Latin letters of its own.</summary>
    internal const string DevanagariFamilyName = "Nirmala UI";

    /// <summary>
    /// The face for Vietnamese. Inter has the letters, but drawn glyph by glyph through GDI its
    /// stacked capitals lose a mark: U+1ED4 came out as U+00D4, U+1EBE as U+00CA. Segoe UI draws them whole.
    /// </summary>
    internal const string VietnameseFamilyName = "Segoe UI";

    /// <summary>
    /// The face of a language Inter cannot draw well - Chinese, Japanese, Korean, Hindi,
    /// Vietnamese - or null for the languages Inter draws (Latin, Cyrillic, Turkish).
    /// </summary>
    internal static string? ScriptFamilyFor(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return null;
        var code = language.Split('-')[0].ToLowerInvariant();
        return code switch
        {
            "zh" => CjkFamilyName,
            "ja" => JapaneseFamilyName,
            "ko" => KoreanFamilyName,
            "hi" => DevanagariFamilyName,
            "vi" => VietnameseFamilyName,
            _ => null
        };
    }

    /// <summary>The face every font is made in while the wizard speaks a language Inter cannot draw; null for Inter.</summary>
    internal static string? ScriptFamilyName { get; private set; }

    /// <summary>
    /// The culture of the wizard's language, for upper-casing its captions. Windows' own format
    /// locale must not decide that: under a Turkish one "install" would be upper-cased with a dotted capital I (U+0130).
    /// </summary>
    internal static System.Globalization.CultureInfo TextCulture { get; private set; } = CultureOf(null);

    private static System.Globalization.CultureInfo CultureOf(string? language)
    {
        try
        {
            return System.Globalization.CultureInfo.GetCultureInfo(string.IsNullOrWhiteSpace(language) ? "en" : language);
        }
        catch (System.Globalization.CultureNotFoundException)
        {
            return System.Globalization.CultureInfo.InvariantCulture;
        }
    }

    /// <summary>Picks the face for <paramref name="language"/>; true when that changed it.</summary>
    internal static bool UseLanguage(string? language)
    {
        TextCulture = CultureOf(language);
        var script = ScriptFamilyFor(language);
        if (script == ScriptFamilyName) return false;
        ScriptFamilyName = script;
        return true;
    }

    /// <summary>
    /// The same size and weight as <paramref name="font"/> in the face now in use, or null when
    /// <paramref name="font"/> is not one of the wizard's own.
    /// </summary>
    internal static Font? Restyle(Font font)
    {
        var name = font.FontFamily.Name;
        int weight;
        // A script face marks 600 as bold; Inter's own fallback is "Segoe UI Semibold", never bold.
        if (name is CjkFamilyName or JapaneseFamilyName or KoreanFamilyName or DevanagariFamilyName or VietnameseFamilyName) weight = font.Bold ? 600 : 400;
        else if (name.StartsWith("Inter", StringComparison.Ordinal)) weight = name.EndsWith("SemiBold", StringComparison.Ordinal) ? 600 : name.EndsWith("Medium", StringComparison.Ordinal) ? 500 : 400;
        else if (name.StartsWith("Segoe UI", StringComparison.Ordinal)) weight = name.EndsWith("Semibold", StringComparison.Ordinal) ? 600 : 400;
        else return null;
        var designPixels = font.Unit == GraphicsUnit.Pixel ? font.Size / WizardDesign.Scale : font.SizeInPoints / 0.75f;
        return Get(designPixels, weight);
    }

    private static int Normalize(int weight) => weight >= 600 ? 600 : weight >= 500 ? 500 : 400;

    private static Dictionary<int, FontFamily?> Load()
    {
        var faces = new Dictionary<int, FontFamily?>();
        foreach (var (weight, file, name) in new[]
                 {
                     (400, "Inter-Regular.ttf", "Inter"),
                     (500, "Inter-Medium.ttf", "Inter Medium"),
                     (600, "Inter-SemiBold.ttf", "Inter SemiBold")
                 })
        {
            faces[weight] = TryAdd(file, name);
        }

        return faces;
    }

    private static FontFamily? TryAdd(string file, string name)
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DexTor.Launcher.Assets.Fonts." + file);
            if (stream is null) return null;
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            // Both GDI+ and GDI keep reading the memory for as long as the font is in use,
            // so it is never freed: three faces, loaded once per process.
            var memory = Marshal.AllocCoTaskMem(bytes.Length);
            Marshal.Copy(bytes, 0, memory, bytes.Length);
            Collection.AddMemoryFont(memory, bytes.Length);
            uint installed = 0;
            _ = AddFontMemResourceEx(memory, (uint)bytes.Length, IntPtr.Zero, ref installed);
            return Collection.Families.FirstOrDefault(family => string.Equals(family.Name, name, StringComparison.Ordinal));
        }
        catch (Exception exception) when (exception is IOException or ExternalException or ArgumentException or OutOfMemoryException)
        {
            return null;
        }
    }

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr AddFontMemResourceEx(IntPtr font, uint length, IntPtr reserved, ref uint installed);
}
