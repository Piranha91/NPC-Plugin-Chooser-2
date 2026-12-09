using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Mutagen.Bethesda.Strings;

namespace NPC_Plugin_Chooser_2.Localization;

/// <summary>
/// The interface languages: exactly the languages of Mutagen's <see cref="Language"/> enum (the
/// list the plugin-localization dropdown offers), each with its translation file's culture code
/// and its name written in that language, so the dropdown can be read by someone who cannot read
/// English.
/// </summary>
public static class InterfaceLanguages
{
    public sealed record Info(Language Language, string Code, string NativeName, bool RightToLeft = false);

    // Bethesda's "Chinese" string files are Traditional Chinese; "ChineseSimplified" is Simplified.
    public static IReadOnlyList<Info> All { get; } = new Info[]
    {
        new(Language.English, "en", "English"),
        new(Language.German, "de", "Deutsch"),
        new(Language.Italian, "it", "Italiano"),
        new(Language.Spanish, "es-ES", "Español (España)"),
        new(Language.Spanish_Mexico, "es-MX", "Español (México)"),
        new(Language.French, "fr", "Français"),
        new(Language.Polish, "pl", "Polski"),
        new(Language.Portuguese_Brazil, "pt-BR", "Português (Brasil)"),
        new(Language.Chinese, "zh-Hant", "繁體中文"),
        new(Language.Russian, "ru", "Русский"),
        new(Language.Japanese, "ja", "日本語"),
        new(Language.Czech, "cs", "Čeština"),
        new(Language.Hungarian, "hu", "Magyar"),
        new(Language.Danish, "da", "Dansk"),
        new(Language.Finnish, "fi", "Suomi"),
        new(Language.Greek, "el", "Ελληνικά"),
        new(Language.Norwegian, "nb", "Norsk (bokmål)"),
        new(Language.Swedish, "sv", "Svenska"),
        new(Language.Turkish, "tr", "Türkçe"),
        new(Language.Arabic, "ar", "العربية", RightToLeft: true),
        new(Language.Korean, "ko", "한국어"),
        new(Language.Thai, "th", "ไทย"),
        new(Language.ChineseSimplified, "zh-Hans", "简体中文"),
    };

    public static Info Get(Language language) => All.First(i => i.Language == language);

    /// <summary>
    /// The language to use when the user has not chosen one: the Windows display language if it
    /// is one of ours, else English.
    /// </summary>
    public static Language FromWindows() => FromCulture(CultureInfo.CurrentUICulture);

    public static Language FromCulture(CultureInfo culture)
    {
        // Exact match first (es-MX, pt-BR, zh-Hans...), then walk up the parent chain
        // (zh-CN -> zh-Hans, de-AT -> de, es-AR -> es -> Spain's file as the closest we have).
        for (var c = culture; !string.IsNullOrEmpty(c.Name); c = c.Parent)
        {
            var hit = All.FirstOrDefault(i => string.Equals(i.Code, c.Name, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit.Language;
            // .NET gives es-AR, es-CO... the parent "es", which would mean Spain's file: send all
            // Spanish outside Spain (and its territories) to the Latin American one.
            if (c.Name.StartsWith("es-", StringComparison.OrdinalIgnoreCase)
                && c.Name.Split('-')[^1].ToUpperInvariant() is not ("ES" or "EA" or "IC" or "GQ"))
                return Language.Spanish_Mexico;
            if (string.Equals(c.Name, "es", StringComparison.OrdinalIgnoreCase)) return Language.Spanish;
            if (string.Equals(c.Name, "pt", StringComparison.OrdinalIgnoreCase)) return Language.Portuguese_Brazil;
            if (string.Equals(c.Name, "no", StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Name, "nn", StringComparison.OrdinalIgnoreCase)) return Language.Norwegian;
        }
        return Language.English;
    }

    /// <summary>The culture code for a stored choice; null (not chosen) follows Windows.</summary>
    public static string CodeFor(Language? chosen) => Get(chosen ?? FromWindows()).Code;
}
