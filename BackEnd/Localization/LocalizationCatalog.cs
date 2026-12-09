using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using NPC_Plugin_Chooser_2.View_Models.Help;
using NPC_Plugin_Chooser_2.Views;

namespace NPC_Plugin_Chooser_2.Localization;

/// <summary>
/// Every translatable text and its English, in one list: <c>Languages/en.json</c> plus the English
/// that lives in code, i.e. the help topics (<see cref="HelpTopicCatalog"/>, kept in C# because
/// their guard test fingerprints them) and the [Description] of each enum the app displays. The
/// translation files are checked and filled in against this list (LocalizationCatalogTests).
/// </summary>
public static class LocalizationCatalog
{
    /// <summary>All keys with their current English, sorted by key.</summary>
    public static SortedDictionary<string, string> BuildMaster(string languagesFolder)
    {
        var master = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in L.ReadEnglish(Path.Combine(languagesFolder, L.EnglishFileName)))
            master[k] = v;
        foreach (var (k, v) in CodeOwnedEnglish())
            master[k] = v;
        return master;
    }

    public static IEnumerable<(string Key, string English)> CodeOwnedEnglish()
    {
        foreach (var topic in HelpTopicCatalog.All)
            foreach (var pair in HelpEntries(topic))
                yield return pair;

        // Enums whose members carry a [Description]: those are what EnumDescriptionConverter shows.
        var enums = typeof(LocalizationCatalog).Assembly.GetTypes()
            .Where(t => t.IsEnum && t.GetFields(BindingFlags.Public | BindingFlags.Static)
                .Any(f => f.GetCustomAttribute<DescriptionAttribute>() != null));
        foreach (var type in enums)
            foreach (Enum value in Enum.GetValues(type))
            {
                var english = EnumDescriptionConverter.GetEnglishEnumDescription(value);
                if (english != value.ToString())
                    yield return ($"Enum.{type.Name}.{value}", english);
            }
    }

    // ---- help topics -----------------------------------------------------------------------

    public static string HelpTitleKey(HelpTopic t) => $"Help.{t.Id}.Title";
    public static string HelpTextKey(HelpTopic t) => $"Help.{t.Id}.Text";
    public static string HelpCaptionKey(HelpTopic t, int picture) => $"Help.{t.Id}.Picture{picture + 1}.Caption";
    public static string HelpColumnKey(HelpTopic t, int picture, int i) => $"Help.{t.Id}.Picture{picture + 1}.Column{i + 1}";
    public static string HelpRowKey(HelpTopic t, int picture, int i) => $"Help.{t.Id}.Picture{picture + 1}.Row{i + 1}";

    public static IEnumerable<(string Key, string English)> HelpEntries(HelpTopic t)
    {
        yield return (HelpTitleKey(t), t.Title);
        yield return (HelpTextKey(t), L.NormalizeNewlines(t.Text));
        for (int p = 0; p < t.Pictures.Count; p++)
        {
            var pic = t.Pictures[p];
            yield return (HelpCaptionKey(t, p), L.NormalizeNewlines(pic.Caption));
            for (int i = 0; i < (pic.ColumnLabels?.Count ?? 0); i++)
                yield return (HelpColumnKey(t, p, i), pic.ColumnLabels![i]);
            for (int i = 0; i < (pic.RowLabels?.Count ?? 0); i++)
                yield return (HelpRowKey(t, p, i), pic.RowLabels![i]);
        }
    }

    /// <summary>A topic as the help window shows it, in the interface language.</summary>
    public static string HelpTitle(HelpTopic t) => L.Tr(HelpTitleKey(t), t.Title);
    public static string HelpText(HelpTopic t) => L.Tr(HelpTextKey(t), t.Text);
}
