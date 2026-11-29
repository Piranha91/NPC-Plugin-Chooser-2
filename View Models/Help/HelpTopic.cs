using System;
using System.Collections.Generic;

namespace NPC_Plugin_Chooser_2.View_Models.Help;

/// <summary>
/// One picture of a help topic: a JPEG in the <c>Help\</c> folder beside the exe, and the caption
/// shown under it. Every caption names the appearance mod and its author. A missing file is
/// skipped, so the topic then shows its text only.
///
/// <para>Most pictures are a grid of equal cells (the compose script lays frames side by side).
/// <paramref name="ColumnLabels"/> are shown above the columns and <paramref name="RowLabels"/>
/// left of the rows, so the reader need not match "top row, left" in a caption against the
/// picture. Their counts must match the grid the file was composed with.</para>
/// </summary>
public sealed record HelpPicture(
    string FileName,
    string Caption,
    IReadOnlyList<string>? ColumnLabels = null,
    IReadOnlyList<string>? RowLabels = null);

/// <summary>
/// One topic of the in-app help ("?" buttons), held as data in <see cref="HelpTopicCatalog"/>.
///
/// <para><see cref="Text"/> is a small markup: paragraphs are separated by a blank line, a line
/// starting with "- " is a bullet, <c>**...**</c> is bold and <c>`...`</c> is monospace.</para>
///
/// <para><see cref="WatchedEnums"/> and <see cref="WatchedTexts"/> are what the topic describes.
/// <c>HelpTopicCatalogTests</c> checks that every option name the app displays for a watched enum
/// appears in <see cref="Text"/>, and that <see cref="ReviewedFingerprint"/> still matches the
/// watched declarations. When an option is added, renamed or reworded, that test fails until the
/// topic (and the README section named by <see cref="ReadmeHeading"/>) has been reviewed and the
/// fingerprint updated.</para>
/// </summary>
/// <param name="Id">The id a "?" button carries (<see cref="HelpTopicIds"/>).</param>
/// <param name="Code">The topic's number in the help proposal and in the file-to-topic table of
/// CLAUDE.md / AGENTS.md (H1 to H12).</param>
public sealed record HelpTopic(
    string Id,
    string Code,
    string Title,
    string Text,
    IReadOnlyList<HelpPicture> Pictures,
    IReadOnlyList<Type> WatchedEnums,
    IReadOnlyList<string> WatchedTexts,
    string ReadmeHeading,
    string ReviewedFingerprint);
