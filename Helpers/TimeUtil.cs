using System;
using System.Collections.Generic;
using System.Linq;
using ScreenTimeTracker.Models;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;

namespace ScreenTimeTracker.Helpers
{
    /// <summary>
    /// Time/interval utilities and chart configuration settings
    /// </summary>
    public static class TimeUtil
    {
        /// <summary>
        /// Formats a <see cref="TimeSpan"/> for general UI display.
        /// </summary>
        public static string FormatTimeSpan(TimeSpan time)
        {
            return TimeFormatter.FormatTimeSpan(time);
        }

        /// <summary>
        /// Label formatter for Y-axis values expressed in hours.
        /// </summary>
        public static string FormatHoursForYAxis(double value)
        {
            var time = TimeSpan.FromHours(value);
            if (time.TotalMinutes < 1)
                return $"{time.TotalSeconds:F0}s";
            if (time.TotalHours < 1)
                return $"{time.TotalMinutes:F0}m";
            return $"{Math.Floor(time.TotalHours)}h";
        }

        /// <summary>
        /// Sums durations of <see cref="AppUsageRecord"/> collection (already de-duplicated upstream).
        /// </summary>
        public static TimeSpan CalculateUniqueTotalTime(IEnumerable<AppUsageRecord> records)
        {
            return records?.Aggregate(TimeSpan.Zero, (sum, r) => sum + r.Duration) ?? TimeSpan.Zero;
        }

        /// <summary>
        /// Configures the default theme and settings for LiveCharts
        /// </summary>
        public static void ConfigureCharts()
        {
            LiveCharts.Configure(config =>
                config
                    .AddSkiaSharp()
                    .AddDefaultMappers()
            );
        }
    }
} 
