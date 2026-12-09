using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace NPC_Plugin_Chooser_2.Localization;

/// <summary>
/// Interface translation. English text lives in <c>Languages/en.json</c> (or, for the help topics
/// and enum labels, in code); each other language is one loose file beside it,
/// <c>Languages/&lt;code&gt;.json</c>, that a native speaker can edit with a text editor. See
/// <c>Languages/README.md</c>.
///
/// <para>Each translated entry stores the English it was translated from. A translation is used
/// only while that English still matches the current English, so a sentence whose meaning changed
/// shows in English until it is translated again instead of showing an outdated translation.</para>
///
/// <para>The text is looked up when it is shown and never changes afterwards, so changing the
/// language takes effect at the next start. The dictionaries are replaced whole and never mutated,
/// so lookups from the patcher's worker threads are safe.</para>
/// </summary>
public static class L
{
    public const string FolderName = "Languages";
    public const string EnglishFileName = "en.json";

    private static IReadOnlyDictionary<string, string> _english = new Dictionary<string, string>();
    private static IReadOnlyDictionary<string, TranslatedEntry> _translated = new Dictionary<string, TranslatedEntry>();

    /// <summary>The culture code of the language in use ("en" when none or English).</summary>
    public static string CurrentCode { get; private set; } = "en";

    /// <summary>Culture of the language in use, for number and date formatting.</summary>
    public static CultureInfo CurrentCulture { get; private set; } = CultureInfo.GetCultureInfo("en");

    /// <summary>
    /// Why the chosen language file could not be read, or null. Shown under the language
    /// dropdown so someone editing a translation can see a broken file at once.
    /// </summary>
    public static string? LoadError { get; private set; }

    public static string LanguagesFolder { get; set; } =
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, FolderName);

    static L()
    {
        // English must be available even if nothing calls Load (tests, the XAML designer).
        try { _english = ReadEnglish(Path.Combine(LanguagesFolder, EnglishFileName)); }
        catch { /* keys show as themselves; Load reports the error */ }
    }

    /// <summary>
    /// Loads English plus the language with the given culture code ("zh-Hans", "de", ...).
    /// Null or "en" means English only. Never throws: a missing or broken file falls back to
    /// English and sets <see cref="LoadError"/>.
    /// </summary>
    public static void Load(string? code)
    {
        LoadError = null;
        IReadOnlyDictionary<string, string> english;
        try
        {
            english = ReadEnglish(Path.Combine(LanguagesFolder, EnglishFileName));
        }
        catch (Exception ex)
        {
            english = new Dictionary<string, string>();
            LoadError = $"{EnglishFileName}: {ex.Message}";
        }

        IReadOnlyDictionary<string, TranslatedEntry> translated = new Dictionary<string, TranslatedEntry>();
        code = string.IsNullOrWhiteSpace(code) ? "en" : code;
        if (!string.Equals(code, "en", StringComparison.OrdinalIgnoreCase))
        {
            var path = Path.Combine(LanguagesFolder, code + ".json");
            try
            {
                translated = ReadTranslation(path);
            }
            catch (Exception ex)
            {
                LoadError = $"{code}.json: {ex.Message}";
                code = "en";
            }
        }

        _english = english;
        _translated = translated;
        CurrentCode = code;
        try { CurrentCulture = CultureInfo.GetCultureInfo(code); }
        catch (CultureNotFoundException) { CurrentCulture = CultureInfo.GetCultureInfo("en"); }
    }

    /// <summary>The text for a key whose English is in <c>en.json</c>.</summary>
    public static string T(string key)
    {
        if (!_english.TryGetValue(key, out var english))
            return key; // a missing key is visible, and LocalizationCatalogTests fails on it
        return Tr(key, english);
    }

    /// <summary>
    /// The text for a key whose English lives in code (help topics, enum descriptions): returns
    /// the translation if there is a current one, else <paramref name="english"/>.
    /// </summary>
    public static string Tr(string key, string english)
    {
        if (_translated.TryGetValue(key, out var entry)
            && entry.Text.Length > 0
            && SameEnglish(entry.English, english))
            return entry.Text;
        return english;
    }

    /// <summary>
    /// <see cref="T"/> with <c>{0}</c>, <c>{1}</c>... filled in. If a translation's placeholders
    /// are broken the English is used, so a translator's mistake never throws.
    /// </summary>
    public static string F(string key, params object?[] args)
    {
        var text = T(key);
        try
        {
            return string.Format(CurrentCulture, text, args);
        }
        catch (FormatException)
        {
            var english = _english.TryGetValue(key, out var e) ? e : key;
            try { return string.Format(CultureInfo.InvariantCulture, english, args); }
            catch (FormatException) { return english; }
        }
    }

    /// <summary>Line endings differ between files (help texts are raw literals in CRLF sources).</summary>
    public static bool SameEnglish(string a, string b) =>
        string.Equals(NormalizeNewlines(a), NormalizeNewlines(b), StringComparison.Ordinal);

    public static string NormalizeNewlines(string s) => s.Replace("\r\n", "\n");

    // ---- file reading ------------------------------------------------------------------------

    public readonly record struct TranslatedEntry(string English, string Text);

    internal static readonly JsonDocumentOptions ForgivingJson = new()
    {
        // Native speakers edit these files by hand: let a stray comma or a // note through.
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    public static IReadOnlyDictionary<string, string> ReadEnglish(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path), ForgivingJson);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in doc.RootElement.GetProperty("strings").EnumerateObject())
            result[p.Name] = p.Value.GetString() ?? string.Empty;
        return result;
    }

    public static IReadOnlyDictionary<string, TranslatedEntry> ReadTranslation(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path), ForgivingJson);
        var result = new Dictionary<string, TranslatedEntry>(StringComparer.Ordinal);
        foreach (var p in doc.RootElement.GetProperty("strings").EnumerateObject())
        {
            var en = p.Value.TryGetProperty("en", out var enEl) ? enEl.GetString() ?? "" : "";
            var tr = p.Value.TryGetProperty("tr", out var trEl) ? trEl.GetString() ?? "" : "";
            result[p.Name] = new TranslatedEntry(en, tr);
        }
        return result;
    }
}
