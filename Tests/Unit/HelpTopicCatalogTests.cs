using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using NPC_Plugin_Chooser_2.View_Models.Help;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// The guard on the in-app help (<see cref="HelpTopicCatalog"/>), proposal section 3.5: it flags
/// that a help topic and its README section need a review when an option they describe changes.
///
/// <para><b>Limit.</b> It sees added, removed and renamed options, and changed watched texts. It
/// cannot see a change of behavior behind an unchanged name; the file-to-topic table in
/// CLAUDE.md / AGENTS.md covers that, as a reminder only.</para>
/// </summary>
public class HelpTopicCatalogTests
{
    [Fact]
    public void EveryTopicId_IsUniqueAndHasATopic()
    {
        HelpTopicCatalog.All.Select(t => t.Id).Should().OnlyHaveUniqueItems();
        HelpTopicCatalog.All.Select(t => t.Code).Should().OnlyHaveUniqueItems();

        var declared = typeof(HelpTopicIds).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(f => (string)f.GetValue(null)!).ToList();
        declared.Should().BeEquivalentTo(HelpTopicCatalog.All.Select(t => t.Id));
    }

    [Fact]
    public void EveryDisplayedOptionName_AppearsInItsTopicsText()
    {
        var missing = (
            from topic in HelpTopicCatalog.All
            let text = HelpMarkup.PlainText(topic.Text)
            from type in topic.WatchedEnums
            from name in HelpTopicWatch.DisplayNames(type)
            where !text.Contains(name.Display, StringComparison.Ordinal)
            select $"{topic.Code} '{topic.Title}' does not mention \"{name.Display}\" ({type.Name}.{name.Member})"
        ).ToList();

        missing.Should().BeEmpty("each option the app shows must be explained in its help topic");
    }

    [Fact]
    public void Fingerprints_MatchTheWatchedDeclarations()
    {
        var stale = HelpTopicCatalog.All
            .Select(t => (Topic: t, Now: HelpTopicWatch.Fingerprint(t)))
            .Where(x => x.Now != x.Topic.ReviewedFingerprint)
            .Select(x => $"{x.Topic.Code} '{x.Topic.Title}': an option or text it describes changed. Review the " +
                         $"topic's text and the README section '{x.Topic.ReadmeHeading}', then set its " +
                         $"ReviewedFingerprint to \"{x.Now}\" (was \"{x.Topic.ReviewedFingerprint}\").")
            .ToList();

        stale.Should().BeEmpty();
    }

    [Fact]
    public void EveryReadmeHeading_StillExists()
    {
        var readme = File.ReadAllLines(Path.Combine(RepositoryRoot(), "README.md"));
        var headings = readme.Where(l => l.StartsWith('#')).Select(l => l.TrimStart('#').Trim()).ToHashSet();

        HelpTopicCatalog.All.Where(t => !headings.Contains(t.ReadmeHeading))
            .Select(t => $"{t.Code}: README has no heading '{t.ReadmeHeading}'")
            .Should().BeEmpty();
    }

    [Fact]
    public void EveryTopic_HasAQuestionMarkButtonInTheViews()
    {
        var xaml = string.Concat(Directory.GetFiles(Path.Combine(RepositoryRoot(), "Views"), "*.xaml")
            .Select(File.ReadAllText));
        var used = Regex.Matches(xaml, @"HelpTopicIds\.(\w+)").Select(m => m.Groups[1].Value).ToHashSet();

        typeof(HelpTopicIds).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => !used.Contains(f.Name))
            .Select(f => f.Name)
            .Should().BeEmpty("every topic must open from at least one \"?\"");
    }

    [Fact]
    public void EveryPicture_IsShippedAndCaptioned()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Help");
        foreach (var topic in HelpTopicCatalog.All)
        foreach (var picture in topic.Pictures)
        {
            picture.Caption.Should().NotBeNullOrWhiteSpace($"{topic.Code} {picture.FileName} needs a caption naming the mod and author");
            File.Exists(Path.Combine(folder, picture.FileName)).Should()
                .BeTrue($"{topic.Code} lists {picture.FileName}, which must be in Help\\ and copied beside the exe");
        }
    }

    [Fact]
    public void Markup_KeepsBoldItalicCodeAndBullets()
    {
        var paragraphs = HelpMarkup.Parse("A **bold** and *italic* `code`.\n\n- one\n- two **b**");
        paragraphs.Should().HaveCount(3);
        paragraphs[0].Runs.Select(r => (r.Text, r.Style)).Should().Equal(
            ("A ", HelpRunStyle.Plain), ("bold", HelpRunStyle.Bold), (" and ", HelpRunStyle.Plain),
            ("italic", HelpRunStyle.Italic), (" ", HelpRunStyle.Plain), ("code", HelpRunStyle.Code), (".", HelpRunStyle.Plain));
        paragraphs[1].IsBullet.Should().BeTrue();
        paragraphs[2].PlainText.Should().Be("two b");
    }

    [Fact]
    public void Texts_UseUsSpelling()
    {
        var british = new[] { "colour", "behaviour", "levelled", "analyse", "favourite", "grey" };
        var hits = (
            from topic in HelpTopicCatalog.All
            let text = (topic.Text + " " + string.Join(" ", topic.Pictures.Select(p =>
                p.Caption + " " + string.Join(" ", p.ColumnLabels ?? Array.Empty<string>()) + " " +
                string.Join(" ", p.RowLabels ?? Array.Empty<string>())))).ToLowerInvariant()
            from word in british
            where text.Contains(word)
            select $"{topic.Code}: \"{word}\""
        ).ToList();
        hits.Should().BeEmpty();
    }

    /// <summary>The app project's folder: the nearest parent of the test output that holds the
    /// app's csproj.</summary>
    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "NPC Plugin Chooser 2.csproj")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("App project folder not found above the test output.");
    }
}
