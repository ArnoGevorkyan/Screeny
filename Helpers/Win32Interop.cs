using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ScreenTimeTracker.Helpers;

internal static class Win32Interop
{
    private const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int ERROR_INSUFFICIENT_BUFFER = 122;
    private const uint MB_ICONERROR = 0x00000010;
    private const uint MB_SETFOREGROUND = 0x00010000;

    internal const int WM_ENDSESSION = 0x0016;
    internal const int WM_GETMINMAXINFO = 0x0024;
    internal const int WM_POWERBROADCAST = 0x0218;
    internal const int PBT_APMSUSPEND = 0x0004;
    internal const int PBT_APMRESUMEAUTOMATIC = 0x0012;
    internal const int PBT_POWERSETTINGCHANGE = 0x8013;
    internal const int DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;
    internal const int GWLP_WNDPROC = -4;

    internal static readonly Guid GuidConsoleDisplayState = new(0x6fe69556, 0x704a, 0x47a0, 0x8f, 0x24, 0xc2, 0x8d, 0x93, 0x6f, 0xda, 0x47);
    internal static readonly Guid GuidSystemAwayMode = new(0x98a7f580, 0x01f7, 0x48aa, 0x9c, 0x0f, 0x44, 0x35, 0x2c, 0x29, 0xe5, 0xc0);
    internal static readonly uint NotifyIconDataSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>();

    internal delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public uint DataLength;
        public byte Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
    }

    [DllImport("Shell32.dll", CharSet = CharSet.Unicode)]
    internal static extern uint ExtractIconEx(string file, int index, out IntPtr large, IntPtr small, uint count);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool Shell_NotifyIcon(uint dwMessage, [In] ref NOTIFYICONDATA lpData);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetPropertyStoreForWindow(IntPtr window, in Guid iid, out IPropertyStore store);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll")]
    internal static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowTextNative(IntPtr hWnd, ref ushort lpString, int nMaxCount);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
    private static extern IntPtr GetClassLongPtr(IntPtr window, int index);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);

    [DllImport("user32.dll", SetLastError = true, EntryPoint = "RegisterPowerSettingNotification", CharSet = CharSet.Unicode)]
    internal static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, int flags);

    [DllImport("user32.dll", SetLastError = true, EntryPoint = "UnregisterPowerSettingNotification", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UnregisterPowerSettingNotification(IntPtr handle);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    internal static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    internal static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    internal static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    internal static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr LoadImage(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool AppendMenu(IntPtr hMenu, uint uFlags, uint uIDNewItem, string lpNewItem);

    [DllImport("user32.dll")]
    internal static extern uint TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    internal static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint processAccess, bool bInheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, ref ushort lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr hProcess, out long creationTime, out long exitTime, out long kernelTime, out long userTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(IntPtr process, ref uint length, ref ushort appId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int GetCurrentPackageFamilyName(ref uint length, StringBuilder family);

    [DllImport("kernel32.dll")]
    internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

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

    internal static void ShowErrorMessageBox(string text, string caption, bool setForeground = false) =>
        MessageBox(IntPtr.Zero, text, caption, setForeground ? MB_ICONERROR | MB_SETFOREGROUND : MB_ICONERROR);

    internal static int TryGetWindowText(IntPtr hWnd, Span<char> buffer)
    {
        if (hWnd == IntPtr.Zero || buffer.IsEmpty) return 0;
        var raw = MemoryMarshal.Cast<char, ushort>(buffer);
        int length = GetWindowTextNative(hWnd, ref MemoryMarshal.GetReference(raw), buffer.Length);
        return length > 0 ? Math.Min(length, buffer.Length - 1) : 0;
    }

    internal static string? TryGetProcessImagePath(int processId)
    {
        if (processId <= 0) return null;
        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
        if (process == IntPtr.Zero) return null;
        try { return QueryProcessImagePath(process); }
        finally { CloseHandle(process); }
    }

    internal static bool TryQueryProcessIdentity<TState, TResult>(
        int processId,
        TState state,
        Func<TState, int, long, (bool Hit, TResult Value)> tryGetCached,
        out long creationTime,
        out bool fromCache,
        out TResult cachedValue,
        out string? executablePath)
    {
        creationTime = 0;
        fromCache = false;
        cachedValue = default!;
        executablePath = null;
        if (processId <= 0) return false;

        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
        if (process == IntPtr.Zero) return false;
        try
        {
            if (GetProcessTimes(process, out long created, out _, out _, out _) && created != 0)
            {
                creationTime = created;
                var cached = tryGetCached(state, processId, created);
                if (cached.Hit)
                {
                    fromCache = true;
                    cachedValue = cached.Value;
                    return true;
                }
            }

            executablePath = QueryProcessImagePath(process);
            return executablePath != null;
        }
        finally { CloseHandle(process); }
    }

    private static string? QueryProcessImagePath(IntPtr process)
    {
        Span<char> stackBuffer = stackalloc char[512];
        var stackRaw = MemoryMarshal.Cast<char, ushort>(stackBuffer);
        int length = stackBuffer.Length;
        if (QueryFullProcessImageName(process, 0, ref MemoryMarshal.GetReference(stackRaw), ref length))
            return length > 0 ? new string(stackBuffer[..length]) : null;

        if (Marshal.GetLastWin32Error() != ERROR_INSUFFICIENT_BUFFER)
            return null;

        char[] rented = ArrayPool<char>.Shared.Rent(32768);
        try
        {
            var rentedRaw = MemoryMarshal.Cast<char, ushort>(rented.AsSpan());
            length = rented.Length;
            return QueryFullProcessImageName(process, 0, ref MemoryMarshal.GetReference(rentedRaw), ref length) && length > 0
                ? new string(rented, 0, length)
                : null;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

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
            Span<char> appIdBuffer = stackalloc char[260];
            var appIdRaw = MemoryMarshal.Cast<char, ushort>(appIdBuffer);
            uint appIdLength = (uint)appIdBuffer.Length;
            int status = GetApplicationUserModelId(process, ref appIdLength, ref MemoryMarshal.GetReference(appIdRaw));
            if (status == 0 && appIdLength > 1)
            {
                var span = appIdBuffer[..Math.Min((int)appIdLength - 1, appIdBuffer.Length)];
                int nul = span.IndexOf('\0');
                if (nul >= 0) span = span[..nul];
                if (span.Length > 0) return (new string(span), null);
            }
            else if (status == ERROR_INSUFFICIENT_BUFFER && appIdLength > 1 && appIdLength <= 4096)
            {
                char[] rented = ArrayPool<char>.Shared.Rent((int)appIdLength);
                try
                {
                    var rentedRaw = MemoryMarshal.Cast<char, ushort>(rented.AsSpan());
                    uint rentedLen = (uint)rented.Length;
                    if (GetApplicationUserModelId(process, ref rentedLen, ref MemoryMarshal.GetReference(rentedRaw)) == 0 && rentedLen > 1)
                    {
                        var span = rented.AsSpan(0, Math.Min((int)rentedLen - 1, rented.Length));
                        int nul = span.IndexOf('\0');
                        if (nul >= 0) span = span[..nul];
                        if (span.Length > 0) return (new string(span), null);
                    }
                }
                finally { ArrayPool<char>.Shared.Return(rented); }
            }

            return (null, QueryProcessImagePath(process));
        }
        finally { CloseHandle(process); }
    }
}
