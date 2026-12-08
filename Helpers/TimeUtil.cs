using System;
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
