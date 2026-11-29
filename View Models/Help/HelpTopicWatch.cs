using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.View_Models.Help;

/// <summary>
/// What a help topic watches, read from the same places the app reads it: the option names the
/// dropdowns show (<see cref="HandlingModeDisplay"/>) and the button labels of the two pre-run
/// windows. Used by the guard test and by <see cref="Fingerprint"/>.
/// </summary>
public static class HelpTopicWatch
{
    /// <summary>The name the app displays for every member of <paramref name="enumType"/>.</summary>
    /// <exception cref="NotSupportedException">The enum has no display mapping here. Add one
    /// before watching it.</exception>
    public static IReadOnlyList<(string Member, string Display)> DisplayNames(Type enumType)
    {
        Func<object, string> display = enumType switch
        {
            _ when enumType == typeof(PatchingMode) => v => HandlingModeDisplay.ToDisplayString((PatchingMode)v),
            _ when enumType == typeof(OutputBackend) => v => HandlingModeDisplay.ToDisplayString((OutputBackend)v),
            _ when enumType == typeof(RecastMode) => v => HandlingModeDisplay.ToDisplayString((RecastMode)v),
            _ when enumType == typeof(TemplateHandlingMode) => v => HandlingModeDisplay.ToDisplayString((TemplateHandlingMode)v),
            _ when enumType == typeof(RecordOverrideHandlingMode) => v => HandlingModeDisplay.ToDisplayString((RecordOverrideHandlingMode)v),
            _ when enumType == typeof(WigHandlingMode) => v => HandlingModeDisplay.ToDisplayString((WigHandlingMode)v),
            _ when enumType == typeof(WigHairTintMode) => v => HandlingModeDisplay.ToDisplayString((WigHairTintMode)v),
            _ when enumType == typeof(AntlerHandlingMode) => v => HandlingModeDisplay.ToDisplayString((AntlerHandlingMode)v),
            _ when enumType == typeof(AntlerBlockScope) => v => HandlingModeDisplay.ToDisplayString((AntlerBlockScope)v),
            _ when enumType == typeof(WigHeadgearChoice) => v => (WigHeadgearChoice)v switch
            {
                WigHeadgearChoice.Forward => VM_WigHeadgearConflictWindow.ForwardButtonText,
                WigHeadgearChoice.Omit => VM_WigHeadgearConflictWindow.OmitButtonText,
                WigHeadgearChoice.ConvertToHeadParts => VM_WigHeadgearConflictWindow.ConvertButtonText,
                _ => v.ToString()!,
            },
            _ when enumType == typeof(RuntimeOutfitWigChoice) => v => (RuntimeOutfitWigChoice)v switch
            {
                RuntimeOutfitWigChoice.KeepInOutfit => VM_RuntimeOutfitWigWindow.ContinueButtonText,
                RuntimeOutfitWigChoice.ForwardToSkin => VM_RuntimeOutfitWigWindow.SkinButtonText,
                RuntimeOutfitWigChoice.ConvertToHeadParts => VM_RuntimeOutfitWigWindow.ConvertButtonText,
                _ => v.ToString()!,
            },
            _ => throw new NotSupportedException($"No display names known for {enumType.Name}."),
        };

        return Enum.GetValues(enumType).Cast<object>()
            .Select(v => (Enum.GetName(enumType, v)!, display(v)))
            .ToList();
    }

    /// <summary>
    /// A short hash of everything the topic watches: each enum's members, their numbers and their
    /// displayed names, and each watched text. It changes when any of them changes.
    /// </summary>
    public static string Fingerprint(HelpTopic topic)
    {
        var sb = new StringBuilder();
        foreach (var type in topic.WatchedEnums)
        {
            sb.Append("enum ").Append(type.FullName).Append('\n');
            foreach (var (member, display) in DisplayNames(type))
            {
                long number = Convert.ToInt64(Enum.Parse(type, member));
                sb.Append(member).Append('=').Append(number).Append(':').Append(display).Append('\n');
            }
        }
        foreach (var text in topic.WatchedTexts)
            sb.Append("text ").Append(text.Replace("\r\n", "\n")).Append('\n');

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash, 0, 8);
    }
}
