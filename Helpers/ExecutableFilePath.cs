using System;
using System.IO;

namespace ScreenTimeTracker.Helpers
{
    internal static class ExecutableFilePath
    {
        internal static DriveType? GetDriveType(string path, Func<string, DriveType>? readDriveType = null)
        {
            if (path.Length < 3 || path[1] != ':' || path[2] != '\\')
                return null;

            var root = path[..3];
            return readDriveType is null ? new DriveInfo(root).DriveType : readDriveType(root);
        }
    }
}
