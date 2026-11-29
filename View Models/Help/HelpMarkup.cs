using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace NPC_Plugin_Chooser_2.View_Models.Help;

public enum HelpRunStyle { Plain, Bold, Italic, Code }

/// <summary>A piece of text in one style.</summary>
public sealed record HelpRun(string Text, HelpRunStyle Style);

/// <summary>A paragraph or a bullet of a help topic.</summary>
public sealed record HelpParagraph(bool IsBullet, IReadOnlyList<HelpRun> Runs)
{
    public string PlainText => string.Concat(Runs.Select(r => r.Text));
}

/// <summary>
/// Parses the markup of <see cref="HelpTopic.Text"/>: blank lines separate paragraphs, a line
/// starting with "- " is a bullet of its own, <c>**bold**</c>, <c>*italic*</c> and
/// <c>`code`</c>. Kept free of WPF so the guard test can read the plain text.
/// </summary>
public static class HelpMarkup
{
    public static IReadOnlyList<HelpParagraph> Parse(string text)
    {
        var result = new List<HelpParagraph>();
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var current = new StringBuilder();

        void Flush()
        {
            if (current.Length > 0) result.Add(new HelpParagraph(false, ParseRuns(current.ToString())));
            current.Clear();
        }

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) { Flush(); continue; }
            if (line.StartsWith("- "))
            {
                Flush();
                result.Add(new HelpParagraph(true, ParseRuns(line.Substring(2))));
                continue;
            }
            if (current.Length > 0) current.Append(' ');
            current.Append(line);
        }
        Flush();
        return result;
    }

    /// <summary>The topic's text as the user reads it, markup removed.</summary>
    public static string PlainText(string text) =>
        string.Join("\n\n", Parse(text).Select(p => p.PlainText));

    private static IReadOnlyList<HelpRun> ParseRuns(string s)
    {
        var runs = new List<HelpRun>();
        var buffer = new StringBuilder();
        var style = HelpRunStyle.Plain;

        void Emit()
        {
            if (buffer.Length > 0) runs.Add(new HelpRun(buffer.ToString(), style));
            buffer.Clear();
        }

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (style != HelpRunStyle.Code && c == '*' && i + 1 < s.Length && s[i + 1] == '*'
                && style != HelpRunStyle.Italic)
            {
                Emit();
                style = style == HelpRunStyle.Bold ? HelpRunStyle.Plain : HelpRunStyle.Bold;
                i++;
            }
            else if (style != HelpRunStyle.Code && style != HelpRunStyle.Bold && c == '*')
            {
                Emit();
                style = style == HelpRunStyle.Italic ? HelpRunStyle.Plain : HelpRunStyle.Italic;
            }
            else if (c == '`' && (style == HelpRunStyle.Plain || style == HelpRunStyle.Code))
            {
                Emit();
                style = style == HelpRunStyle.Code ? HelpRunStyle.Plain : HelpRunStyle.Code;
            }
            else buffer.Append(c);
        }
        Emit();
        return runs;
    }
}
