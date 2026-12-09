using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;

namespace NPC_Plugin_Chooser_2.Localization;

/// <summary>
/// <c>Text="{loc:T Settings.Display.Theme}"</c>: the interface text for a key in
/// <c>Languages/en.json</c>, in the language in use. Resolved once when the element loads.
/// Declare <c>xmlns:loc="clr-namespace:NPC_Plugin_Chooser_2.Localization"</c> in the file.
/// </summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension : MarkupExtension
{
    public TExtension() { }
    public TExtension(string key) { Key = key; }

    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider) => L.T(Key);
}

/// <summary>
/// For text with one bound value in it, which <c>StringFormat</c> cannot translate:
/// <c>Text="{Binding Count, Converter={x:Static loc:LocFormat.Instance}, ConverterParameter=Mods.NpcCount}"</c>
/// where the key's English is e.g. <c>"{0} NPCs"</c>.
/// </summary>
public sealed class LocFormat : IValueConverter, IMultiValueConverter
{
    public static LocFormat Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        L.F(parameter as string ?? string.Empty, value);

    /// <summary>MultiBinding form: <c>{0}</c>, <c>{1}</c>... are the bindings in order.</summary>
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture) =>
        L.F(parameter as string ?? string.Empty,
            values.Select(v => v == DependencyProperty.UnsetValue ? null : v).ToArray());

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
