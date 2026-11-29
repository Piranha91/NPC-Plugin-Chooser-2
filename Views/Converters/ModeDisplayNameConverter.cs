using System;
using System.Globalization;
using System.Windows.Data;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.View_Models;

namespace NPC_Plugin_Chooser_2.Views;

/// <summary>
/// Shows a mode enum by the name the Settings tab uses for it (<see cref="HandlingModeDisplay"/>),
/// for dropdowns that bind the enum values directly, such as the setup wizard's. Other values
/// fall back to their own name.
/// </summary>
public sealed class ModeDisplayNameConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        PatchingMode m => HandlingModeDisplay.ToDisplayString(m),
        OutputBackend b => HandlingModeDisplay.ToDisplayString(b),
        RecastMode r => HandlingModeDisplay.ToDisplayString(r),
        null => string.Empty,
        _ => value.ToString() ?? string.Empty,
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
