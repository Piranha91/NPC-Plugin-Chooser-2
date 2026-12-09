using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Mutagen.Bethesda.Strings;
using NPC_Plugin_Chooser_2.Localization;
using Xunit;
using Xunit.Abstractions;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// The guard on the interface translations (<c>Languages/</c>, see its README.md).
///
/// <para>Fails when code or XAML uses a key that <c>en.json</c> lacks, when a translation's
/// placeholders differ from its English, or when a file cannot be read. Missing and outdated
/// translations are only reported: a language may be incomplete, and shows English there.</para>
///
/// <para>With the environment variable <c>NPC2_SYNC_TRANSLATIONS=1</c> it also rewrites the files
/// in the source tree: sorts <c>en.json</c>, creates a file for every interface language that has
/// none, adds new keys with an empty <c>tr</c>, removes deleted keys, and moves a translation whose
/// English has changed to <c>old_tr</c>.</para>
/// </summary>
public class LocalizationCatalogTests
{
    private readonly ITestOutputHelper _output;
    public LocalizationCatalogTests(ITestOutputHelper output) => _output = output;

    private static string AppRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "NPC Plugin Chooser 2.csproj")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("App project folder not found above the test output.");
    }

    private static string LanguagesFolder => Path.Combine(AppRoot(), L.FolderName);

    private static readonly Regex Placeholder = new(@"\{(\d+)(?:[,:][^}]*)?\}", RegexOptions.Compiled);

    // ---- keys used in code ------------------------------------------------------------------

    private static readonly Regex CsKey = new(@"\bL\.[TF]\(\s*""([^""]+)""", RegexOptions.Compiled);
    private static readonly Regex XamlKey = new(@"\{loc:T\s+(?:Key=)?([\w.\-]+)\s*\}", RegexOptions.Compiled);
    private static readonly Regex ConverterParameter = new(@"ConverterParameter=[""']?([\w.\-]+)", RegexOptions.Compiled);

    private static IEnumerable<string> SourceFiles()
    {
        var root = AppRoot();
        return Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
            .Where(f =>
            {
                var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                return !rel.StartsWith("bin/") && !rel.StartsWith("obj/") && !rel.StartsWith("Tests/")
                       && !rel.StartsWith(".claude/") && !rel.Contains("/bin/") && !rel.Contains("/obj/");
            });
    }

    public static IEnumerable<(string File, string Key)> KeysUsedInCode()
    {
        foreach (var file in SourceFiles())
        {
            var text = StripComments(file, File.ReadAllText(file));
            foreach (Match m in CsKey.Matches(text)) yield return (file, m.Groups[1].Value);
            foreach (Match m in XamlKey.Matches(text)) yield return (file, m.Groups[1].Value);
            // LocFormat takes its key from the ConverterParameter of the same binding.
            int at = 0;
            while ((at = text.IndexOf("LocFormat.Instance", at, StringComparison.Ordinal)) >= 0)
            {
                int from = Math.Max(0, at - 400);
                var window = text.Substring(from, Math.Min(text.Length - from, 800));
                var nearest = ConverterParameter.Matches(window).Cast<Match>()
                    .OrderBy(m => Math.Abs(from + m.Index - at)).FirstOrDefault();
                if (nearest != null) yield return (file, nearest.Groups[1].Value);
                at += 1;
            }
        }
    }

    private static readonly Regex XamlComment = new(@"<!--.*?-->", RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>Examples in comments are not uses. C#: whole-line // and /// comments.</summary>
    private static string StripComments(string file, string text)
    {
        if (file.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
            return XamlComment.Replace(text, "");
        return string.Join("\n", text.Split('\n').Where(line =>
        {
            var t = line.TrimStart();
            return !t.StartsWith("//") && !t.StartsWith("*") && !t.StartsWith("/*");
        }));
    }

    [Fact]
    public void EveryKeyUsedInCode_IsInEnJson()
    {
        var english = L.ReadEnglish(Path.Combine(LanguagesFolder, L.EnglishFileName));
        var missing = KeysUsedInCode()
            .Where(u => !english.ContainsKey(u.Key))
            .Select(u => $"{u.Key}  ({Path.GetRelativePath(AppRoot(), u.File)})")
            .Distinct().OrderBy(s => s).ToList();
        missing.Should().BeEmpty("every key the code looks up must have its English in Languages/en.json");
    }

    [Fact]
    public void UnusedEnglishKeys_AreReported()
    {
        var english = L.ReadEnglish(Path.Combine(LanguagesFolder, L.EnglishFileName));
        var used = KeysUsedInCode().Select(u => u.Key).ToHashSet();
        var unused = english.Keys.Where(k => !used.Contains(k)).OrderBy(k => k).ToList();
        // Informational: a key built at run time (L.T($"...")) is not seen by the scan.
        _output.WriteLine($"{unused.Count} key(s) in en.json not found in code:");
        foreach (var k in unused) _output.WriteLine("  " + k);
    }

    // ---- the language list -----------------------------------------------------------------

    [Fact]
    public void InterfaceLanguages_CoverEveryMutagenLanguage()
    {
        InterfaceLanguages.All.Where(i => i.GameLanguage != null).Select(i => i.GameLanguage!.Value)
            .Should().BeEquivalentTo(Enum.GetValues<Language>());
        InterfaceLanguages.All.Select(i => i.Code).Should().OnlyHaveUniqueItems();
        InterfaceLanguages.All.Select(i => i.Code).Should().Contain("uk");
    }

    [Theory]
    [InlineData("zh-CN", "zh-Hans")]
    [InlineData("zh-TW", "zh-Hant")]
    [InlineData("de-AT", "de")]
    [InlineData("pt-PT", "pt-BR")]
    [InlineData("es-AR", "es-MX")]
    [InlineData("es-ES", "es-ES")]
    [InlineData("nb-NO", "nb")]
    [InlineData("uk-UA", "uk")]
    [InlineData("he-IL", "he")]
    [InlineData("ar-EG", "ar")]
    [InlineData("en-GB", "en")]
    [InlineData("vi-VN", "en")]
    public void WindowsCulture_MapsToTheNearestLanguage(string culture, string expected)
    {
        InterfaceLanguages.FromCulture(System.Globalization.CultureInfo.GetCultureInfo(culture)).Code
            .Should().Be(expected);
    }

    [Theory]
    [InlineData("uk", "uk")]
    [InlineData("DE", "de")]
    [InlineData("German", "de")]            // saved by name in early builds
    [InlineData("ChineseSimplified", "zh-Hans")]
    public void StoredChoice_MapsToItsFile(string stored, string expected)
    {
        InterfaceLanguages.CodeFor(stored).Should().Be(expected);
    }

    // ---- translation files -----------------------------------------------------------------

    [Fact]
    public void CodeOwnedKeys_AreUnique()
    {
        LocalizationCatalog.CodeOwnedEnglish().Select(e => e.Key).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Translations_ParseAndKeepTheirPlaceholders()
    {
        var master = LocalizationCatalog.BuildMaster(LanguagesFolder);
        var problems = new List<string>();
        foreach (var info in InterfaceLanguages.All.Where(i => i.Code != "en"))
        {
            var path = Path.Combine(LanguagesFolder, info.Code + ".json");
            if (!File.Exists(path)) continue;
            IReadOnlyDictionary<string, L.TranslatedEntry> entries;
            try { entries = L.ReadTranslation(path); }
            catch (Exception ex) { problems.Add($"{info.Code}.json cannot be read: {ex.Message}"); continue; }

            foreach (var (key, entry) in entries)
            {
                if (entry.Text.Length == 0 || !master.TryGetValue(key, out var english) || !L.SameEnglish(entry.English, english))
                    continue;
                var want = Placeholders(english);
                var have = Placeholders(entry.Text);
                if (!want.SetEquals(have))
                    problems.Add($"{info.Code}.json {key}: placeholders {{{string.Join(",", have)}}} but the English has {{{string.Join(",", want)}}}");
            }
        }
        problems.Should().BeEmpty();
    }

    private static HashSet<string> Placeholders(string s) =>
        Placeholder.Matches(s).Select(m => m.Groups[1].Value).ToHashSet();

    [Fact]
    public void Translations_ReportCoverage_AndSyncWhenAsked()
    {
        bool sync = Environment.GetEnvironmentVariable("NPC2_SYNC_TRANSLATIONS") == "1";
        var master = LocalizationCatalog.BuildMaster(LanguagesFolder);
        _output.WriteLine($"{master.Count} texts in all.");

        if (sync)
            WriteEnglish(Path.Combine(LanguagesFolder, L.EnglishFileName));

        foreach (var info in InterfaceLanguages.All.Where(i => i.Code != "en"))
        {
            var path = Path.Combine(LanguagesFolder, info.Code + ".json");
            var file = File.Exists(path) ? ReadRaw(path) : new RawFile(null, new());
            int done = 0, missing = 0, stale = 0;
            var updated = new SortedDictionary<string, RawEntry>(StringComparer.Ordinal);
            foreach (var (key, english) in master)
            {
                file.Entries.TryGetValue(key, out var e);
                if (e == null) { missing++; updated[key] = new RawEntry(english, "", null); continue; }
                if (L.SameEnglish(e.En, english))
                {
                    if (e.Tr.Length > 0) done++; else missing++;
                    updated[key] = e with { En = english, OldTr = e.Tr.Length > 0 ? null : e.OldTr };
                }
                else
                {
                    stale++;
                    updated[key] = new RawEntry(english, "", e.Tr.Length > 0 ? e.Tr : e.OldTr);
                }
            }
            int removed = file.Entries.Keys.Count(k => !master.ContainsKey(k));
            _output.WriteLine($"{info.Code,-8} {info.NativeName,-20} translated {done,5}  missing {missing,5}  outdated {stale,5}  no longer used {removed,4}"
                              + (File.Exists(path) ? "" : "  (no file yet)"));

            if (sync)
                WriteTranslation(path, file.About ?? DefaultAbout(info), updated);
        }
        if (!sync)
            _output.WriteLine("Set NPC2_SYNC_TRANSLATIONS=1 to update the files (see Languages/README.md).");
    }

    // ---- raw file reading/writing for the sync ---------------------------------------------

    private sealed record RawEntry(string En, string Tr, string? OldTr);
    private sealed record RawFile(JsonElement? About, Dictionary<string, RawEntry> Entries);

    private static RawFile ReadRaw(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });
        JsonElement? about = doc.RootElement.TryGetProperty("_about", out var a) ? a.Clone() : null;
        var entries = new Dictionary<string, RawEntry>(StringComparer.Ordinal);
        foreach (var p in doc.RootElement.GetProperty("strings").EnumerateObject())
        {
            string Get(string name) => p.Value.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";
            var old = Get("old_tr");
            entries[p.Name] = new RawEntry(Get("en"), Get("tr"), old.Length > 0 ? old : null);
        }
        return new RawFile(about, entries);
    }

    private static JsonElement DefaultAbout(InterfaceLanguages.Info info)
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["language"] = info.NativeName,
            ["code"] = info.Code,
            ["translators"] = Array.Empty<string>(),
            ["note"] = "How to edit this file: see README.md in this folder. Change only the \"tr\" texts.",
        }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        // Keep every script readable in the file; only quotes, backslashes and control
        // characters are escaped.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static void WriteEnglish(string path)
    {
        var english = new SortedDictionary<string, string>(
            (IDictionary<string, string>)L.ReadEnglish(path).ToDictionary(p => p.Key, p => p.Value), StringComparer.Ordinal);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteStartObject("strings");
            foreach (var (k, v) in english) w.WriteString(k, v);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        WriteUtf8(path, ms.ToArray());
    }

    private static void WriteTranslation(string path, JsonElement about, SortedDictionary<string, RawEntry> entries)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, WriterOptions))
        {
            w.WriteStartObject();
            w.WritePropertyName("_about");
            about.WriteTo(w);
            w.WriteStartObject("strings");
            foreach (var (k, e) in entries)
            {
                w.WriteStartObject(k);
                w.WriteString("en", e.En);
                w.WriteString("tr", e.Tr);
                if (!string.IsNullOrEmpty(e.OldTr)) w.WriteString("old_tr", e.OldTr);
                w.WriteEndObject();
            }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        WriteUtf8(path, ms.ToArray());
    }

    private static void WriteUtf8(string path, byte[] json)
    {
        // UTF-8 without BOM, CRLF like the rest of the repository's text files, final newline.
        var text = Encoding.UTF8.GetString(json).Replace("\r\n", "\n").Replace("\n", "\r\n") + "\r\n";
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }
}
