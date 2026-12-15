using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Microsoft.UI.Xaml;
using SkiaSharp;
using System.Globalization;
using System.Runtime.InteropServices;

namespace ScreenTimeTracker.Helpers
{
    public class ChartHelper
    {
        private static SKColor GetSeriesColor()
        {
            try
            {
                if (Application.Current?.Resources is { } resources &&
                    resources.TryGetValue("SystemAccentColor", out object? accentColorObj) &&
                    accentColorObj is Windows.UI.Color accentColor)
                    return new SKColor(accentColor.R, accentColor.G, accentColor.B);
            }
            catch (Exception ex) when (ex is InvalidOperationException or COMException) { }
            return SKColors.DodgerBlue;
        }

        private static SolidColorPaint CreateSeparatorPaint() => new(SKColors.LightGray.WithAlpha(100));

        private static Axis[] CreateXAxes(IList<string> labels, double rotation, double minStep) =>
        [
            new Axis
            {
                Labels = labels,
                LabelsRotation = rotation,
                ForceStepToMin = true,
                MinStep = minStep,
                TextSize = 11,
                SeparatorsPaint = CreateSeparatorPaint()
            }
        ];

        private static Axis[] CreateYAxes(double maxLimit, double minStep) =>
        [
            new Axis
            {
                Name = string.Empty,
                NamePaint = null,
                NameTextSize = 12,
                TextSize = 11,
                MinLimit = 0,
                MaxLimit = maxLimit,
                ForceStepToMin = true,
                MinStep = minStep,
                Labeler = TimeUtil.FormatHoursForYAxis,
                SeparatorsPaint = CreateSeparatorPaint()
            }
        ];

        private static ColumnSeries<double> CreateColumnSeries(List<double> values, SKColor seriesColor) =>
            new()
            {
                Values = values,
                Fill = new SolidColorPaint(seriesColor),
                Stroke = null,
                Name = "Usage"
            };

        internal static void UpdateUsageChart(
            LiveChartsCore.SkiaSharpView.WinUI.CartesianChart chart,
            DashboardReport report,
            DateTime selectedDate,
            DateTime? selectedEndDate = null)
        {
            if (chart == null || report == null) return;

            var now = DateTime.Now;
            if (selectedEndDate is not { })
            {
                var hourlySlots = report.HourlyHours is { Length: 48 } h ? (double[])h.Clone() : new double[48];
                var hasSlot = report.HasHourlySlot is { Length: 48 } s ? (bool[])s.Clone() : new bool[48];
                ApplyHourlyChart(chart, hourlySlots, hasSlot, selectedDate, now);
            }
            else
            {
                var rangeStartDate = selectedDate.Date;
                int daysToShow = Math.Max(1, (selectedEndDate.Value.Date - rangeStartDate).Days + 1);
                var dailyHours = report.DailyHours is { Length: var len } d && len == daysToShow ? d : new double[daysToShow];
                ApplyDailyChart(chart, dailyHours, rangeStartDate, now);
            }
        }

        private static void ApplyHourlyChart(
            LiveChartsCore.SkiaSharpView.WinUI.CartesianChart chart,
            double[] hourlySlots,
            bool[] hasSlot,
            DateTime selectedDate,
            DateTime now)
        {
            var seriesColor = GetSeriesColor();
            var today = now.Date;
            var accessibleBars = new List<(string Hour, string Duration)>();
            {
                var nonZeroHours = new List<int>(24);
                for (int hr = 0; hr < 24; hr++)
                {
                    if (hasSlot[hr << 1] || hasSlot[(hr << 1) | 1])
                        nonZeroHours.Add(hr);
                }

                bool hasUsage = nonZeroHours.Count > 0;
                if (!hasUsage)
                {
                    hourlySlots[now.Hour << 1] = 0.001;
                    hasSlot[now.Hour << 1] = true;
                    nonZeroHours.Add(now.Hour);
                }

                bool showCompact = selectedDate.Date == today || selectedDate.Date == today.AddDays(-1);

                List<int> displayHours;
                if (showCompact)
                {
                    displayHours = nonZeroHours;
                }
                else
                {
                    int earliestHour = nonZeroHours[0];
                    int latestHour = nonZeroHours[^1];
                    int filteredStartHour;
                    int filteredEndHour;

                    if (nonZeroHours.Count <= 3)
                    {
                        int middleHour = (earliestHour + latestHour) / 2;
                        filteredStartHour = Math.Clamp(middleHour - 3, 0, earliestHour);
                        filteredEndHour = Math.Clamp(middleHour + 3, latestHour, 23);
                    }
                    else
                    {
                        filteredStartHour = Math.Max(0, earliestHour - 1);
                        filteredEndHour = Math.Min(23, latestHour + 1);
                    }

                    while (filteredEndHour - filteredStartHour < 5 && (filteredStartHour > 0 || filteredEndHour < 23))
                    {
                        if (filteredStartHour > 0) filteredStartHour--; else filteredEndHour++;
                    }

                    displayHours = new List<int>(Math.Max(0, filteredEndHour - filteredStartHour + 1));
                    for (int h = filteredStartHour; h <= filteredEndHour; h++)
                        displayHours.Add(h);
                }

                var values = new List<double>(displayHours.Count + 1);
                var labels = new List<string>(displayHours.Count + 1);
                bool useShortLabels = chart.ActualWidth < 500;
                bool useMediumLabels = !useShortLabels && chart.ActualWidth < 700;

                foreach (int hr in displayHours)
                {
                    int clockHour = hr % 12 == 0 ? 12 : hr % 12;
                    string period = hr >= 12 ? "PM" : "AM";
                    string hour = $"{clockHour} {period}";
                    string label = useShortLabels ? $"{clockHour}{(hr >= 12 ? "p" : "a")}"
                        : useMediumLabels ? $"{clockHour}{period}" : hour;
                    int firstIdx = hr << 1;
                    int secondIdx = firstIdx | 1;
                    bool hasRepeatedHour = hasSlot[secondIdx];
                    if (!showCompact || !hasRepeatedHour || hasSlot[firstIdx])
                    {
                        AddBar(hourlySlots[firstIdx],
                            hasRepeatedHour ? $"{label} (1st)" : label,
                            hasRepeatedHour ? $"{hour} (first occurrence)" : hour);
                    }
                    if (hasRepeatedHour)
                        AddBar(hourlySlots[secondIdx], $"{label} (2nd)", $"{hour} (second occurrence)");
                }

                void AddBar(double hours, string axisLabel, string hour)
                {
                    values.Add(hours);
                    labels.Add(axisLabel);
                    if (hasUsage && hours > 0)
                    {
                        var duration = TimeSpan.FromTicks((long)Math.Round(hours * TimeSpan.TicksPerHour));
                        accessibleBars.Add((hour, TimeFormatter.FormatTimeSpan(duration)));
                    }
                }

                // Reuse existing series to avoid visual jump animations on every live tick.
                if (chart.Series?.FirstOrDefault() is ColumnSeries<double> existingSeries)
                {
                    existingSeries.Values = values;
                }
                else
                {
                    var series = CreateColumnSeries(values, seriesColor);
                    series.Padding = 0;
                    series.AnimationsSpeed = TimeSpan.Zero;
                    series.EasingFunction = null;
                    chart.Series = [series];
                }

                chart.AnimationsSpeed = TimeSpan.Zero;
                chart.XAxes = CreateXAxes(labels, useShortLabels ? 0 : 45, 1);
                chart.YAxes = CreateYAxes(1, 0.25);
            }

            chart.LegendPosition = LiveChartsCore.Measure.LegendPosition.Hidden;

            if (chart.Parent is HourlyChartHost host)
                host.SetBars(accessibleBars);
        }

        private static void ApplyDailyChart(
            LiveChartsCore.SkiaSharpView.WinUI.CartesianChart chart,
            double[] dailyHours,
            DateTime rangeStartDate,
            DateTime now)
        {
            var seriesColor = GetSeriesColor();
            var today = now.Date;
            var yesterday = today.AddDays(-1);
            var culture = CultureInfo.CurrentCulture;
            int daysToShow = dailyHours.Length;
            {
                var values = new List<double>(daysToShow);
                var labels = new List<string>(daysToShow);
                bool allZero = true;
                double maxValue = 0;
                int todayIndex = -1;

                for (int i = 0; i < daysToShow; i++)
                {
                    var date = rangeStartDate.AddDays(i);
                    double hours = dailyHours[i];
                    values.Add(hours);
                    if (hours >= 0.0001) allZero = false;
                    if (hours > maxValue) maxValue = hours;

                    if (date == today)
                    {
                        todayIndex = i;
                        labels.Add("Today");
                    }
                    else if (date == yesterday)
                    {
                        labels.Add("Yesterday");
                    }
                    else
                    {
                        labels.Add(date.ToString("MMM d", culture));
                    }
                }

                if (allZero || maxValue < 0.001)
                {
                    values[todayIndex >= 0 ? todayIndex : values.Count - 1] = 0.001;
                    maxValue = 0.001;
                }

                double yAxisMax = Math.Ceiling((maxValue switch
                {
                    < 0.005 => 0.01,
                    < 0.05 => 0.1,
                    < 0.5 => 1,
                    _ => Math.Ceiling(maxValue * 1.2)
                }) / 2) * 2;

                bool rotateDateLabels = labels.Count > 12;
                double minStep = Math.Max(1, Math.Ceiling(labels.Count / 12.0));

                const double baseHourStep = 2;
                const int standardMaxYAxisIntervals = 6;
                double yAxisStep = baseHourStep;
                if (yAxisMax > baseHourStep * standardMaxYAxisIntervals)
                {
                    int maxYAxisIntervals = rotateDateLabels ? 4 : standardMaxYAxisIntervals;
                    yAxisStep = baseHourStep * Math.Ceiling(yAxisMax / (baseHourStep * maxYAxisIntervals));
                }

                var series = CreateColumnSeries(values, seriesColor);
                series.MaxBarWidth = 30;
                chart.XAxes = CreateXAxes(labels, rotateDateLabels ? 45 : 0, minStep);
                chart.YAxes = CreateYAxes(yAxisMax, yAxisStep);
                chart.Series = [series];
            }

            chart.LegendPosition = LiveChartsCore.Measure.LegendPosition.Hidden;

            if (chart.Parent is HourlyChartHost host)
                host.SetBars([]);
        }
    }
}
