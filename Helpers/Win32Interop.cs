using System;
using System.Runtime.InteropServices;
using System.Text;

namespace ScreenTimeTracker.Helpers
{
    internal static class Win32Interop
    {
        [DllImport("Shell32.dll", CharSet = CharSet.Unicode)]
        internal static extern uint ExtractIconEx(string file, int index, out IntPtr large, IntPtr small, uint count);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool DestroyIcon(IntPtr hIcon);

        // For Window-handle icon extraction
        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, IntPtr lParam,
            uint flags, uint timeout, out IntPtr result);

        [DllImport("user32.dll")]
        internal static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
        private static extern IntPtr GetClassLongPtr(IntPtr window, int index);

        internal static IntPtr GetWindowIcon(IntPtr window)
        {
            const uint WM_GETICON = 0x007F;
            const uint SMTO_ABORTIFHUNG = 0x0002;
            if (SendMessageTimeout(window, WM_GETICON, (IntPtr)1, IntPtr.Zero, SMTO_ABORTIFHUNG, 100, out var handle) == IntPtr.Zero)
                return IntPtr.Zero;
            if (handle == IntPtr.Zero)
                SendMessageTimeout(window, WM_GETICON, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 100, out handle);
            if (handle == IntPtr.Zero) handle = GetClassLongPtr(window, -14);
            return handle != IntPtr.Zero ? handle : GetClassLongPtr(window, -34);
        }

        // For QueryFullProcessImageName
        internal const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern IntPtr OpenProcess(uint processAccess, bool bInheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        internal static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int GetApplicationUserModelId(IntPtr process, ref uint length, StringBuilder appId);

        [DllImport("shell32.dll", ExactSpelling = true)]
        private static extern int SHGetPropertyStoreForWindow(IntPtr window, in Guid iid, out IPropertyStore store);

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int PropVariantClear(ref PropVariant value);

        [ComImport]
        [Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            void GetCount(out uint count);
            void GetAt(uint index, out PropertyKey key);
            [PreserveSig]
            int GetValue(in PropertyKey key, out PropVariant value);
        }

        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct PropertyKey(Guid FormatId, uint PropertyId);

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PropVariant
        {
            [FieldOffset(0)] public ushort Type;
            [FieldOffset(8)] public IntPtr String;
        }

        internal static (string? AppId, string? ExecutablePath) ReadMediaIdentity(IntPtr window, int processId)
        {
            if (SHGetPropertyStoreForWindow(window, typeof(IPropertyStore).GUID, out var store) == 0)
            {
                var appUserModelId = new PropertyKey(new Guid("9f4c2855-9f79-4b39-a8d0-e1d42de1d5f3"), 5);
                try
                {
                    int result = store.GetValue(appUserModelId, out var value);
                    try
                    {
                        if (result == 0 && value.Type == 31 && Marshal.PtrToStringUni(value.String) is { Length: > 0 } id)
                            return (id, null);
                    }
                    finally { PropVariantClear(ref value); }
                }
                finally { Marshal.ReleaseComObject(store); }
            }

            var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
            if (process == IntPtr.Zero) return default;
            try
            {
                var buffer = new StringBuilder(260);
                uint appIdLength = (uint)buffer.Capacity;
                if (GetApplicationUserModelId(process, ref appIdLength, buffer) == 0 && buffer.Length > 0)
                    return (buffer.ToString(), null);

                buffer.Clear();
                int pathLength = buffer.Capacity;
                return QueryFullProcessImageName(process, 0, buffer, ref pathLength)
                    ? (null, buffer.ToString()) : default;
            }
            finally { CloseHandle(process); }
        }
    }
}
