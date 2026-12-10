using System;
using System.Globalization;

namespace ScreenTimeTracker.Helpers
{
    public partial class DatePickerPopup
    {
        internal static string FormatPeriod(DateTime start, DateTime? end)
        {
            var culture = CultureInfo.CurrentCulture;
            if (end is not DateTime last || last == start) return start.ToString("MMM d, yyyy", culture);

            var calendar = culture.DateTimeFormat.Calendar;
            var sameYear = calendar.GetYear(start) == calendar.GetYear(last)
                && calendar.GetEra(start) == calendar.GetEra(last);
            var first = start.ToString(sameYear ? "MMM d" : "MMM d, yyyy", culture);
            return $"{first} – {last.ToString("MMM d, yyyy", culture)}";
        }
    }
}
