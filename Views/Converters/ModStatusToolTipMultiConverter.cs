// Add this converter, e.g., in Views/Converters folder
using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media; // For Brushes if needed later

namespace NPC_Plugin_Chooser_2.Views
{
    public class ModStatusToolTipMultiConverter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values.Length < 3 ||
                !(values[0] is bool hasMugshotPath) ||
                !(values[1] is bool hasModPaths) ||
                !(values[2] is bool isMugshotOnly))
            {
                return L.T("Converters.ModStatus.Unknown"); // Default or error
            }

            string baseStatus;
            if (hasMugshotPath && hasModPaths) baseStatus = L.T("Converters.ModStatus.Ok");
            else if (!hasMugshotPath && hasModPaths) baseStatus = L.T("Converters.ModStatus.NoMugshotPath");
            else if (hasMugshotPath && !hasModPaths) baseStatus = L.T("Converters.ModStatus.NoModPaths");
            else baseStatus = L.T("Converters.ModStatus.Incomplete");

            if (isMugshotOnly)
            {
                return baseStatus + "\n" + L.T("Converters.ModStatus.MugshotOnlyNote");
            }
            else
            {
                return baseStatus;
            }
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }
}