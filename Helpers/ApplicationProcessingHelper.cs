using ScreenTimeTracker.Models;
using System;
using System.IO;

namespace ScreenTimeTracker.Helpers
{
    /// <summary>
    /// Helper class for processing application records and normalizing names
    /// </summary>
    public static class ApplicationProcessingHelper
    {
        /// <summary>
        /// Process an application record to improve naming
        /// </summary>
        public static void ProcessApplicationRecord(AppUsageRecord record)
            => ProcessApplicationRecord(record, GetModulePath, ReadVersionNames);

        internal static void ProcessApplicationRecord(AppUsageRecord record, Func<int, string?> getModulePath,
            Func<string, (string? ProductName, string? FileDescription)> readVersionNames,
            Func<string, DriveType>? readDriveType = null)
        {
            if (record == null) return;
            
            var stableProcessName = ApplicationNameNormalizer.NormalizeProcessName(record.ProcessName);

            // Try to use the executable's ProductName, or its FileDescription for generic Windows tools, as a friendly display label.
            try
            {
                if (record.ProcessId > 0)
                {
                    var modulePath = getModulePath(record.ProcessId);
                    if (modulePath != null && ExecutableFilePath.GetDriveType(modulePath, readDriveType) is
                        DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram)
                    {
                        var info = readVersionNames(modulePath);
                        if (FriendlyName(info.ProductName, info.FileDescription) is { } name)
                        {
                            record.ApplicationName = name;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
                System.ComponentModel.Win32Exception or FileNotFoundException) { }

            record.ProcessName = stableProcessName;
            if (string.IsNullOrWhiteSpace(record.ApplicationName))
            {
                record.ApplicationName = stableProcessName;
            }
        }

        private static string? GetModulePath(int processId)
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return process.MainModule?.FileName;
        }

        private static (string? ProductName, string? FileDescription) ReadVersionNames(string path)
        {
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
            return (info.ProductName, info.FileDescription);
        }

        private const string GenericWindowsProductName = "Microsoft® Windows® Operating System";

        internal static string? FriendlyName(string? productName, string? fileDescription) =>
            !string.IsNullOrWhiteSpace(productName) && productName != GenericWindowsProductName ? productName
            : !string.IsNullOrWhiteSpace(fileDescription) ? fileDescription
            : null;
    }
}
