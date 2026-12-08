using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using LiveChartsCore.Defaults;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using ScreenTimeTracker.Models;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ScreenTimeTracker.Helpers
{
    /// <summary>
    /// Helper class for chart visualization and time formatting
    /// </summary>
    public class ChartHelper
    {
        /// <summary>
        /// Updates the usage chart with hourly data
        /// </summary>
        /// <param name="chart">The chart control to update</param>
        /// <param name="usageRecords">Collection of usage records to visualize</param>
        /// <param name="viewMode">The chart view mode (Hourly or Daily)</param>
        /// <param name="timePeriod">The time period (Daily, Weekly, etc.)</param>
        /// <param name="selectedDate">The selected date for filtering</param>
        /// <param name="selectedEndDate">Optional end date for range selection</param>
        /// <returns>The total time calculated from the records</returns>
        public static TimeSpan UpdateUsageChart(
            LiveChartsCore.SkiaSharpView.WinUI.CartesianChart chart, 
            IEnumerable<AppUsageRecord> usageRecords,
            ChartViewMode viewMode,
            TimePeriod timePeriod,
            DateTime selectedDate,
            DateTime? selectedEndDate = null)
        {
            if (chart == null)
            {
                return TimeSpan.Zero;
            }

            // Use unique-time calculation to avoid double-counting overlapping apps
            TimeSpan totalTime = TimeUtil.CalculateUniqueTotalTime(usageRecords);
            
            // Get system accent color for chart series
            SKColor seriesColor;
            
            // Try to get the system accent color
            try
            {
                if (Application.Current.Resources.TryGetValue("SystemAccentColor", out object accentColorObj) && 
                    accentColorObj is Windows.UI.Color accentColor)
                {
                    seriesColor = new SKColor(accentColor.R, accentColor.G, accentColor.B);
                }
                else
                {
                    // Default fallback color if system accent color isn't available
                    seriesColor = SKColors.DodgerBlue;
                }
            }
            catch
            {
                // Fallback color if anything goes wrong
                seriesColor = SKColors.DodgerBlue;
            }
            
            var accessibleBars = new List<(string Hour, string Duration)>();
            if (viewMode == ChartViewMode.Hourly)
            {
                var now = DateTime.Now;
                var hourlyUsage = UsageIntervals.HourlyHours(usageRecords, TimeZoneInfo.Local, now);
                var nonZeroHours = hourlyUsage.Keys.Select(bin => bin.Hour).Distinct().OrderBy(hour => hour).ToList();

                bool hasUsage = nonZeroHours.Count > 0;
                if (!hasUsage)
                {
                    hourlyUsage[(now.Hour, false)] = 0.001;
                    nonZeroHours.Add(now.Hour);
                }

                // Determine if we should show a compact view (no empty bars)
                bool showCompact = selectedEndDate == null &&
                                   (selectedDate.Date == DateTime.Today || selectedDate.Date == DateTime.Today.AddDays(-1));

                List<int> displayHours;
                int filteredStartHour = 0;
                int filteredEndHour   = 23;

                if (showCompact)
                {
                    // Show only hours that actually have usage
                    displayHours = nonZeroHours;
                }
                else
                {
                    // Original padding/min-range logic ----------------------
                    int earliestHour = nonZeroHours.First();
                    int latestHour   = nonZeroHours.Last();

                    if (nonZeroHours.Count <= 3)
                    {
                        int middleHour       = (earliestHour + latestHour) / 2;
                        filteredStartHour    = Math.Clamp(middleHour - 3, 0, earliestHour);
                        filteredEndHour      = Math.Clamp(middleHour + 3, latestHour, 23);
                    }
                    else
                    {
                        filteredStartHour    = Math.Max(0, earliestHour - 1);
                        filteredEndHour      = Math.Min(23, latestHour + 1);
                    }

                    // Ensure at least 6 visible hours
                    while (filteredEndHour - filteredStartHour < 5 && (filteredStartHour > 0 || filteredEndHour < 23))
                    {
                        if (filteredStartHour > 0) filteredStartHour--; else filteredEndHour++;
                    }

                    // For today, never show future hours
                    if (selectedDate.Date == DateTime.Today)
                    {
                        int nowHour = DateTime.Now.Hour;
                        if (filteredEndHour > nowHour) filteredEndHour = nowHour;
                    }

                    displayHours = Enumerable.Range(filteredStartHour, filteredEndHour - filteredStartHour + 1).ToList();
                }

                // Build values + labels ---------------------------------------------------
                var values = new List<double>();
                var labels = new List<string>();

                bool useShortLabels = chart.ActualWidth < 500;

                foreach (int hr in displayHours)
                {
                    int clockHour = hr % 12 == 0 ? 12 : hr % 12;
                    string period = hr >= 12 ? "PM" : "AM";
                    string hour = $"{clockHour} {period}";
                    string label = useShortLabels ? $"{clockHour}{(hr >= 12 ? "p" : "a")}"
                        : chart.ActualWidth < 700 ? $"{clockHour}{period}" : hour;
                    bool hasRepeatedHour = hourlyUsage.TryGetValue((hr, true), out var repeated);
                    if (!showCompact || !hasRepeatedHour || hourlyUsage.ContainsKey((hr, false)))
                    {
                        AddBar(hourlyUsage.GetValueOrDefault((hr, false)),
                            hasRepeatedHour ? $"{label} (1st)" : label,
                            hasRepeatedHour ? $"{hour} (first occurrence)" : hour);
                    }
                    if (hasRepeatedHour)
                    {
                        AddBar(repeated, $"{label} (2nd)", $"{hour} (second occurrence)");
                    }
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

                double maxValue = values.Count > 0 ? values.Max() : 0;
                
                // Determine a good Y-axis maximum based on the actual data
                double yAxisMax = maxValue;
                if (yAxisMax < 0.005) yAxisMax = 0.01;  // Very small values
                else if (yAxisMax < 0.05) yAxisMax = 0.1;  // Small values
                else if (yAxisMax < 0.5) yAxisMax = 1;  // Medium values
                else yAxisMax = Math.Ceiling(yAxisMax * 1.2);  // Large values
                
                // Create column series for hourly usage (values already clamped to max 1h)
                var columnSeries = new ColumnSeries<double>
                {
                    Values       = values,
                    Fill         = new SolidColorPaint(seriesColor),
                    Stroke       = null,
                    Padding      = 0,
                    Name         = "Usage",
                    AnimationsSpeed = TimeSpan.Zero,
                    EasingFunction  = null
                };

                // To avoid the visual "jump" each second, keep the same series instance if one already
                // exists; otherwise assign the new one.  This prevents LiveCharts from animating in a
                // fresh collection every tick.
                if (chart.Series?.FirstOrDefault() is ColumnSeries<double> existingSeries)
                {
                    existingSeries.Values = values;
                }
                else
                {
                chart.Series = new ISeries[] { columnSeries };
                }

                // Ensure the chart itself does not animate property changes.
                chart.AnimationsSpeed = TimeSpan.Zero;

                // Category X-axis using hour labels
                chart.XAxes = new Axis[]
                {
                    new Axis
                    {
                        Labels = labels,
                        LabelsRotation = useShortLabels ? 0 : 45,
                        ForceStepToMin = true,
                        MinStep        = 1,
                        TextSize       = 11,
                        SeparatorsPaint = new SolidColorPaint(SKColors.LightGray.WithAlpha(100))
                    }
                };

                // Set up Y-axis fixed from 0 to 1 hour
                chart.YAxes = new Axis[]
                {
                    new Axis
                    {
                        Name            = string.Empty,
                        NamePaint       = null,
                        NameTextSize    = 12,
                        TextSize        = 11,
                        MinLimit        = 0,
                        MaxLimit        = 1,
                        ForceStepToMin  = true,
                        MinStep         = 0.25,
                        Labeler         = TimeUtil.FormatHoursForYAxis,
                        SeparatorsPaint = new SolidColorPaint(SKColors.LightGray.WithAlpha(100))
                    }
                };
            }
            else // Daily view
            {
                int daysToShow;
                DateTime rangeStartDate; // Use a specific variable for the range start

                if (selectedEndDate.HasValue && selectedDate.Date <= selectedEndDate.Value.Date)
                {
                    // Handle custom date range or "Last 7 Days" selection
                    rangeStartDate = selectedDate.Date;
                    daysToShow = (selectedEndDate.Value.Date - selectedDate.Date).Days + 1;
                }
                else // Single date or standard weekly view based on selectedDate
                {
                    // Determine days based on time period (defaulting to daily if unsure)
                    daysToShow = (timePeriod == TimePeriod.Weekly) ? 7 : 1;
                    // Calculate start date based on the END date (selectedDate) for standard views
                    rangeStartDate = selectedDate.Date.AddDays(-(daysToShow - 1));
                }

                var today = DateTime.Today;
                var yesterday = today.AddDays(-1);
                var culture = CultureInfo.CurrentCulture;
                var intervalsByDay = new List<(DateTime Start, DateTime End)>?[daysToShow];

                foreach (var record in usageRecords)
                {
                    var start = record.StartTime;
                    var end   = record.EndTime ?? (record.IsFocused ? DateTime.Now : record.StartTime + record.Duration);
                    if (end <= start) continue;

                    int dayIndex = (start.Date - rangeStartDate).Days;
                    if (dayIndex < 0 || dayIndex >= daysToShow) continue;

                    (intervalsByDay[dayIndex] ??= []).Add((start, end));
                }

                var values = new List<double>(daysToShow);
                var labels = new List<string>(daysToShow);
                for (int i = 0; i < daysToShow; i++)
                {
                    var date = rangeStartDate.AddDays(i);
                    var intervals = intervalsByDay[i];
                    double hours = intervals is null
                        ? 0
                        : Math.Min(24, UsageIntervals.Merge(intervals).Sum(iv => (iv.End - iv.Start).TotalHours));
                    values.Add(hours);
                    labels.Add(date == today ? "Today" : date == yesterday ? "Yesterday" : date.ToString("MMM d", culture));
                }

                // If all values are zero, add a tiny value to make the chart visible
                bool allZero = values.All(v => v < 0.0001);
                double maxValue = values.Count > 0 ? values.Max() : 0;
                
                if (allZero || maxValue < 0.001)
                {
                    // Only add the tiny value to today or the last day if today isn't in range
                    int todayIndex = labels.IndexOf("Today");
                    if (todayIndex >= 0)
                    {
                        values[todayIndex] = 0.001;
                    }
                    else
                    {
                        values[values.Count - 1] = 0.001;
                    }
                    maxValue = 0.001;
                }

                // Determine a good Y-axis maximum based on the actual data
                double yAxisMax = maxValue;
                if (yAxisMax < 0.005) yAxisMax = 0.01;  // Very small values
                else if (yAxisMax < 0.05) yAxisMax = 0.1;  // Small values
                else if (yAxisMax < 0.5) yAxisMax = 1;  // Medium values
                else yAxisMax = Math.Ceiling(yAxisMax * 1.2);  // Large values
                
                // Для недельного режима: округляем максимум до ближайшего чётного часа
                if (timePeriod == TimePeriod.Weekly)
                {
                    yAxisMax = Math.Ceiling(yAxisMax / 2) * 2;
                }

                // Create the column series with system accent color
                var columnSeries = new ColumnSeries<double>
                {
                    Values = values,
                    Fill = new SolidColorPaint(seriesColor), // Use system accent color
                    Stroke = null, // No border
                    MaxBarWidth = 30, // Limit maximum width for better appearance with few columns
                    Name = "Usage"
                };

                // Set up the axes with improved contrast
                // --- Improve X-axis label readability for long ranges ---
                // Dynamically choose a step (how many labels to skip) based on the
                // number of points to display.  Also tilt the text to avoid overlap.

                int labelCount = labels.Count;
                // Aim to render ~ 10-12 labels maximum for readability
                double targetLabelCount = 12;
                double minStep = Math.Max(1, Math.Ceiling(labelCount / targetLabelCount));

                // Rotate labels only up to 45° for readability
                bool rotateDateLabels = labelCount > 12;
                double rotation = rotateDateLabels ? 45 : 0;

                const double baseHourStep = 2;
                const int standardMaxYAxisIntervals = 6;
                double yAxisStep = timePeriod == TimePeriod.Weekly || yAxisMax > 4 ? baseHourStep : (yAxisMax < 0.1 ? 0.05 : 0.5);
                if (yAxisMax > baseHourStep * standardMaxYAxisIntervals)
                {
                    int maxYAxisIntervals = rotateDateLabels ? 4 : standardMaxYAxisIntervals;
                    yAxisStep = baseHourStep * Math.Ceiling(yAxisMax / (baseHourStep * maxYAxisIntervals));
                }

                chart.XAxes = new Axis[]
                {
                    new Axis
                    {
                        Labels         = labels,
                        LabelsRotation = rotation,
                        ForceStepToMin = true,
                        MinStep        = minStep,
                        TextSize       = 11,
                        SeparatorsPaint = new SolidColorPaint(SKColors.LightGray.WithAlpha(100))
                    }
                };

                chart.YAxes = new Axis[]
                {
                    new Axis
                    {
                        Name            = string.Empty,
                        NamePaint       = null,
                        NameTextSize    = 12,
                        TextSize        = 11,
                        MinLimit        = 0,
                        MaxLimit        = yAxisMax,
                        ForceStepToMin  = true,
                        MinStep         = yAxisStep,
                        Labeler         = TimeUtil.FormatHoursForYAxis,
                        SeparatorsPaint = new SolidColorPaint(SKColors.LightGray.WithAlpha(100)) // Subtle grid lines
                    }
                };

                // Update the chart with new series
                chart.Series = new ISeries[] { columnSeries };
            }
            
            // Set additional chart properties for better appearance
            chart.LegendPosition = LiveChartsCore.Measure.LegendPosition.Hidden;
            
            if (chart.Parent is HourlyChartHost host)
                host.SetBars(accessibleBars);

            return totalTime;
        }

    }
}
