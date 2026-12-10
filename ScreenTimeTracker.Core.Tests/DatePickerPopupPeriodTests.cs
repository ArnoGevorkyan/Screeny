using System.Globalization;
using ScreenTimeTracker.Helpers;

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public class DatePickerPopupPeriodTests
{
    [TestMethod]
    [DataRow("ar-SA", "2024-07-04", "2024-07-10", true)]
    [DataRow("ar-SA", "2024-07-10", "2024-07-16", false)]
    [DataRow("ar-SA", "2024-12-29", "2025-01-04", false)]
    [DataRow("en-US", "2024-12-29", "2025-01-04", true)]
    [DataRow("en-US", "2025-01-04", "2025-01-10", false)]
    [DataRow("ja-JP", "2019-04-30", "2019-05-01", true)]
    [DataRow("ja-JP", "1989-01-08", "2019-05-01", true)]
    public void FormatPeriod_Range_UsesBothYearsOnlyAcrossDisplayYears(
        string locale, string from, string to, bool showFirstYear)
    {
        var culture = new CultureInfo(locale, false);
        if (locale == "ja-JP") culture.DateTimeFormat.Calendar = new JapaneseCalendar();

        var start = DateTime.ParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var end = DateTime.ParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var first = start.ToString(showFirstYear ? "MMM d, yyyy" : "MMM d", culture);
        var last = end.ToString("MMM d, yyyy", culture);

        Assert.AreEqual($"{first} – {last}", FormatPeriodInCulture(start, end, culture));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void FormatPeriod_SingleDay_UsesOneFullDate(bool explicitEnd)
    {
        var culture = new CultureInfo("ar-SA", false);
        var day = new DateTime(2024, 7, 4);

        Assert.AreEqual(day.ToString("MMM d, yyyy", culture),
            FormatPeriodInCulture(day, explicitEnd ? day : null, culture));
    }

    private static string FormatPeriodInCulture(DateTime start, DateTime? end, CultureInfo culture)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = culture;
            return DatePickerPopup.FormatPeriod(start, end);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
