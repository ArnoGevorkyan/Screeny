using System.Runtime.InteropServices;

namespace ScreenTimeTracker.Helpers;

public sealed class TrayIconHelper : IDisposable
{
    private const uint WM_TRAYICON_MSG = 0x0401;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONUP = 0x0205;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_LEFTALIGN = 0x0000;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x0010;
    private const uint LR_DEFAULTSIZE = 0x0040;
    private const uint LR_SHARED = 0x8000;

    private const uint IDM_SHOW = 1001;
    private const uint IDM_EXIT = 1002;
    private const uint IDM_RESET = 1003;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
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

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, [In] ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, uint uIDNewItem, string lpNewItem);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Win32Interop.POINT lpPoint);

    private readonly IntPtr _hWnd;
    private readonly IntPtr _hIcon;
    private readonly uint _taskbarCreatedMessage;
    private IntPtr _hContextMenu;
    private bool _isIconAdded;
    private bool _disposed;
    private NOTIFYICONDATA _notifyIconData;

    public event EventHandler? ShowClicked;
    public event EventHandler? ExitClicked;
    public event EventHandler? ResetClicked;

    public TrayIconHelper(IntPtr ownerHwnd)
    {
        if (ownerHwnd == IntPtr.Zero)
            throw new ArgumentException("Owner window handle cannot be zero.", nameof(ownerHwnd));

        _hWnd = ownerHwnd;
        _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");

        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "screeny icon.ico");
        if (File.Exists(iconPath))
            _hIcon = LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, 0, 0, LR_LOADFROMFILE | LR_DEFAULTSIZE | LR_SHARED);

        _hContextMenu = CreatePopupMenu();
        if (_hContextMenu != IntPtr.Zero)
        {
            AppendMenu(_hContextMenu, MF_STRING, IDM_SHOW, "Show");
            AppendMenu(_hContextMenu, MF_SEPARATOR, 0, string.Empty);
            AppendMenu(_hContextMenu, MF_STRING, IDM_RESET, "Delete all data…");
            AppendMenu(_hContextMenu, MF_SEPARATOR, 0, string.Empty);
            AppendMenu(_hContextMenu, MF_STRING, IDM_EXIT, "Exit");
        }
    }

    public void AddIcon(string tip = "Screeny")
    {
        if (_disposed || _hIcon == IntPtr.Zero || _hWnd == IntPtr.Zero) return;

        _notifyIconData = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hWnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON_MSG,
            hIcon = _hIcon,
            szTip = tip
        };
        RegisterIcon();
    }

    private void RegisterIcon()
    {
        if (Shell_NotifyIcon(NIM_ADD, ref _notifyIconData) || Shell_NotifyIcon(NIM_MODIFY, ref _notifyIconData))
            _isIconAdded = true;
    }

    public void RemoveIcon()
    {
        if (_isIconAdded && Shell_NotifyIcon(NIM_DELETE, ref _notifyIconData))
            _isIconAdded = false;
    }

    private void ShowContextMenu()
    {
        if (_hContextMenu == IntPtr.Zero) return;

        GetCursorPos(out var pt);
        uint command = TrackPopupMenu(_hContextMenu, TPM_LEFTALIGN | TPM_RETURNCMD, pt.X, pt.Y, 0, _hWnd, IntPtr.Zero);
        if (command == IDM_SHOW) ShowClicked?.Invoke(this, EventArgs.Empty);
        else if (command == IDM_RESET) ResetClicked?.Invoke(this, EventArgs.Empty);
        else if (command == IDM_EXIT) ExitClicked?.Invoke(this, EventArgs.Empty);
    }

    public void HandleWindowMessage(uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (_disposed) return;

        if (_taskbarCreatedMessage != 0 && msg == _taskbarCreatedMessage)
        {
            if (_notifyIconData.cbSize != 0) RegisterIcon();
            return;
        }

        if (msg != WM_TRAYICON_MSG) return;
        if ((uint)lParam == WM_RBUTTONUP) ShowContextMenu();
        else if ((uint)lParam == WM_LBUTTONUP) ShowClicked?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RemoveIcon();
        if (_hContextMenu != IntPtr.Zero)
        {
            DestroyMenu(_hContextMenu);
            _hContextMenu = IntPtr.Zero;
        }
    }
}
