// Views/Converters/ModSettingLinkButtonTooltipConverter.cs
using System;
using System.Globalization;
using System.Windows.Data;

namespace NPC_Plugin_Chooser_2.Views // Or NPC_Plugin_Chooser_2.Views.Converters
{
    public class ModSettingLinkButtonTooltipConverter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values == null || values.Length < 2)
            {
                return L.T("Converters.ModLink.ShowNpcs"); // Default fallback
            }

            bool hasValidMugshots = false;
            if (values[0] is bool bVal)
            {
                hasValidMugshots = bVal;
            }

            int npcCount = 0;
            if (values[1] is int iVal)
            {
                npcCount = iVal;
            }

            if (hasValidMugshots)
            {
                return L.T("Converters.ModLink.ShowAllMugshots");
            }
            else if (npcCount > 0) 
            {
                return npcCount == 1
                    ? L.F("Converters.ModLink.ShowPlaceholders.One", npcCount)
                    : L.F("Converters.ModLink.ShowPlaceholders.Many", npcCount);
            }
            else
            {
                return L.T("Converters.ModLink.NoNpcs");
            }
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }
}