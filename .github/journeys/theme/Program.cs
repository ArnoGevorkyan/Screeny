using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;
using Microsoft.Win32;
using Screen = System.Windows.Forms.Screen;

internal sealed class Probe(Process app, string output)
{
    private const uint ContrastOn = 1;
    private const double MinimumContrast = 4.5;
    private const byte Tab = 0x09, Enter = 0x0D, Escape = 0x1B;
    private const string DateButton = "DatePickerButton";
    private const string Preset = "Last 7 days";
    private const string Personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private static readonly string[] LightSettings = ["AppsUseLightTheme", "SystemUsesLightTheme"];
    private static readonly Rectangle Axis = Rectangle.FromLTRB(50, 167, 73, 286);
    private static readonly Rectangle Caption = Rectangle.FromLTRB(315, 518, 400, 536);
    private nint _window;
    private int _failures;
    private string _phase = "startup";
    private int _activationRequests;
    private int _recoveryClicks;

    [MTAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (!OperatingSystem.IsWindows() || !Environment.UserInteractive ||
                RuntimeInformation.OSArchitecture != Architecture.X64 ||
                Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
                Process.GetCurrentProcess().SessionId == 0 || Process.GetProcessesByName("Screeny").Length != 0)
                throw new InvalidOperationException("Refusing to change theme settings outside an unused GitHub-hosted interactive x64 Windows desktop.");
            SetProcessDpiAwarenessContext(-4);
            using var key = Registry.CurrentUser.OpenSubKey(Personalize, writable: true)
                ?? throw new InvalidOperationException("Windows personalization settings are unavailable.");
            var previousLight = LightSettings.Select(name => (int?)key.GetValue(name)).ToArray();
            var previousContrast = ReadContrast();
            try
            {
                if ((previousContrast.Flags & ContrastOn) != 0)
                    SetContrast(previousContrast with { Flags = previousContrast.Flags & ~ContrastOn });
                ApplyTheme(key, light: true);
                using var app = Process.Start(new ProcessStartInfo(args[0])
                {
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(args[0])!
                }) ?? throw new InvalidOperationException("Failed to launch Screeny.");
                var probe = new Probe(app, args[1]);
                try
                {
                    probe.Run(key, previousContrast);
                    return probe._failures == 0 ? 0 : 1;
                }
                finally
                {
                    if (!app.HasExited)
                    {
                        app.Kill();
                        if (!app.WaitForExit(5000))
                            throw new InvalidOperationException("Owned Screeny process did not exit.");
                    }
                    else
                    {
                        Console.WriteLine($"EARLY EXIT pid={app.Id} utc={DateTime.UtcNow:O} code=0x{app.ExitCode:X8} " +
                            $"phase={probe._phase}; activationRequests={probe._activationRequests} recoveryClicks={probe._recoveryClicks}");
                    }
                }
            }
            finally
            {
                try
                {
                    SetContrast(previousContrast);
                    WaitFor("restore Windows contrast", ReadContrast, observed =>
                        (observed.Flags & ContrastOn) == (previousContrast.Flags & ContrastOn) &&
                        ((previousContrast.Flags & ContrastOn) == 0 || observed.Scheme == previousContrast.Scheme));
                }
                finally
                {
                    for (var i = 0; i < LightSettings.Length; i++)
                    {
                        if (previousLight[i] is int value)
                            key.SetValue(LightSettings[i], value, RegistryValueKind.DWord);
                        else
                            key.DeleteValue(LightSettings[i], throwOnMissingValue: false);
                    }
                    BroadcastTheme();
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Theme journey setup, input, or cleanup failed: {ex.Message}");
            return 1;
        }
    }

    private void Run(RegistryKey key, ContrastState originalContrast)
    {
        _window = WaitFor("owned Screeny window", () =>
        {
            app.Refresh();
            var hwnd = app.MainWindowHandle;
            GetWindowThreadProcessId(hwnd, out var pid);
            return pid == app.Id ? hwnd : 0;
        }, hwnd => hwnd != 0, 30000);
        var area = Screen.PrimaryScreen!.WorkingArea;
        ShowWindow(_window, 9);
        if (area.Width < 1008 || area.Height < 712 || GetDpiForWindow(_window) != 96 ||
            !SetWindowPos(_window, 0, area.X + 8, area.Y + 8, 1000, 704, 0x0004))
            throw new InvalidOperationException($"SCRE-136 pixel regions require 96 DPI and a 1000×704 window; working area is {area}.");
        RestoreForeground();
        if (!SetCursorPos(area.X + 48, area.Y + 53))
            throw new InvalidOperationException("Could not move the pointer away from the caption buttons.");
        WaitFor("tracking starts", () => Text(Id("TrackingStatusText")), name => name == "Active", 30000);
        var tracking = Id("TrackingStatusButton")!;
        ((InvokePattern)tracking.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        WaitFor("tracking paused on synthetic history", () => Text(Id("TrackingStatusText")), name => name == "Paused");
        var normalLight = WaitForNormalTheme("light-startup", light: true);
        BeginPhase("commit Last 7 days");
        OpenPicker();
        TabTo(Preset, byId: false);
        Key(Enter);
        WaitFor("synthetic Last 7 days chart", () => Text(Id(DateButton)) + " | " + Text(Id("ChartTimeValue")),
            value => value == Preset + " | 20h 56m 20s", 15000);
        WaitFor("picker dismissed by preset", PickerOpen, open => !open);

        var off = originalContrast with { Flags = originalContrast.Flags & ~ContrastOn };
        foreach (var (scheme, tag, light) in new[]
        {
            ("High Contrast Black", "black", false),
            ("High Contrast White", "white", true)
        })
        {
            BeginPhase($"apply {scheme}");
            SetContrast(off with { Flags = off.Flags | ContrastOn, Scheme = scheme });
            var palette = WaitFor(scheme + " effective native palette", ReadPalette,
                p => p.Contrast && p.Scheme == scheme && Contrast(p.Ink, p.Surface) >= MinimumContrast &&
                     (Luminance(p.Surface) > Luminance(p.Ink)) == light);
            Console.WriteLine($"PALETTE {scheme}: {Hex(palette.Ink)} on {Hex(palette.Surface)} hwnd=0x{_window:x}");
            WaitForDashboard(tag, pixel => pixel == palette.Surface);
            Measure(tag, "dashboard", Axis);
            BeginPhase($"open {tag} picker");
            OpenPicker();
            TabTo("Today", byId: false);
            Measure(tag, "picker-focus", Caption);
            BeginPhase($"close {tag} picker");
            ClosePicker();
        }

        BeginPhase("turn contrast off");
        SetContrast(off);
        WaitForNormalTheme("light", light: true, normalLight);
        BeginPhase("open light picker");
        OpenPicker();
        TabTo("Today", byId: false);
        Measure("light", "picker-focus", Caption);
        foreach (var (tag, light) in new[] { ("dark", false), ("light-return", true) })
        {
            BeginPhase($"apply {tag}");
            ApplyTheme(key, light);
            WaitForNormalTheme(tag, light, light ? normalLight : null);
            BeginPhase($"check {tag} picker");
            var stayedOpen = PickerOpen();
            Console.WriteLine($"TRANSITION {tag}: picker remained open={stayedOpen} hwnd=0x{_window:x}");
            if (!stayedOpen) OpenPicker();
            TabTo("Today", byId: false);
            Measure(tag, "picker-transition", Caption);
            ClosePicker();
            Measure(tag, "dashboard", Axis);
            OpenPicker();
            TabTo("Today", byId: false);
            Measure(tag, "picker-reopen", Caption);
        }
        ClosePicker();
        Console.WriteLine($"RESULT theme contrast failures={_failures}; required ratio={MinimumContrast}:1");
    }

    private int WaitForNormalTheme(string tag, bool light, int? expectedSurface = null)
    {
        WaitFor(tag + " contrast disabled", ReadPalette, palette => !palette.Contrast);
        return WaitForDashboard(tag, pixel => expectedSurface is int expected
            ? pixel == expected
            : light ? Luminance(pixel) > 0.65 : Luminance(pixel) < 0.1);
    }

    private int WaitForDashboard(string tag, Func<int, bool> ready)
    {
        BeginPhase($"wait for {tag} pixels after native palette");
        var pixel = WaitFor<int?>(tag + " rendered dashboard palette", () =>
        {
            if (TryRestoreForeground() != _window) return null;
            using var bitmap = Capture();
            return bitmap.GetPixel(10, 100).ToArgb();
        }, observed => observed is int color && ready(color))!.Value;
        Console.WriteLine($"DASHBOARD {tag}: {Hex(pixel)} hwnd=0x{_window:x}");
        Thread.Sleep(1100);
        MeasureCaptionButtons(tag);
        return pixel;
    }

    private void MeasureCaptionButtons(string tag)
    {
        using var bitmap = Capture();
        bitmap.Save(Path.Combine(output, $"contrast-caption-buttons-{tag}.png"), ImageFormat.Png);
        foreach (var (name, inset) in new[] { ("Minimize", 116), ("Maximize", 70), ("Close", 24) })
            CheckContrast(bitmap, tag, name, new Rectangle(bitmap.Width - inset - 8, 2, 16, 14));
    }

    private void Measure(string tag, string frame, Rectangle crop)
    {
        using var bitmap = Capture();
        bitmap.Save(Path.Combine(output, $"contrast-{frame}-{tag}.png"), ImageFormat.Png);
        var subject = frame == "dashboard" ? "chart axis" : "picker draft caption";
        CheckContrast(bitmap, tag, $"{frame} {subject}", crop);
    }

    private void CheckContrast(Bitmap bitmap, string tag, string subject, Rectangle crop)
    {
        var colors = Enumerable.Range(crop.Top, crop.Height).SelectMany(y =>
            Enumerable.Range(crop.Left, crop.Width).Select(x => bitmap.GetPixel(x, y).ToArgb()))
            .GroupBy(color => color).OrderByDescending(group => group.Count()).ToArray();
        var background = colors[0].Key;
        var foreground = colors.Skip(1).Where(group => group.Count() >= 4)
            .OrderByDescending(group => Math.Abs(Luminance(group.Key) - Luminance(background))).FirstOrDefault();
        if (foreground is null)
        {
            _failures++;
            Console.WriteLine($"FAIL {tag} {subject}: no repeated glyph color in {crop} on {Hex(background)}");
            return;
        }
        var ratio = Contrast(foreground.Key, background);
        var passed = ratio >= MinimumContrast;
        if (!passed) _failures++;
        Console.WriteLine(FormattableString.Invariant(
            $"{(passed ? "PASS" : "FAIL")} {tag} {subject}: {Hex(foreground.Key)} on {Hex(background)}, {ratio:F2}:1 (WCAG ≥{MinimumContrast}:1)"));
    }

    private Bitmap Capture()
    {
        RequireForeground();
        if (!GetWindowRect(_window, out var r))
            throw new InvalidOperationException("Could not read the original Screeny window bounds.");
        var result = DwmGetWindowAttribute(_window, 9, out var visible, Marshal.SizeOf<Rect>());
        if (result != 0) throw new InvalidOperationException($"DWM frame query failed: 0x{result:x}.");
        var shown = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        shown.Inflate(-8, -8);
        var frame = Rectangle.FromLTRB(visible.Left, visible.Top, visible.Right, visible.Bottom);
        if (shown.Width != 984 || shown.Height != 688 || !frame.Contains(shown) || !Screen.PrimaryScreen!.WorkingArea.Contains(shown))
            throw new InvalidOperationException($"SCRE-136 pixel regions require a visible 984×688 capture; got crop {shown}, DWM frame {frame}.");
        var bitmap = new Bitmap(shown.Width, shown.Height);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.CopyFromScreen(shown.X, shown.Y, 0, 0, shown.Size);
        return bitmap;
    }

    private void OpenPicker()
    {
        TabTo(DateButton, byId: true);
        Key(Enter);
        WaitFor("Enter opens calendar", PickerOpen, open => open);
    }

    private void ClosePicker()
    {
        Key(Escape);
        WaitFor("Escape closes calendar", PickerOpen, open => !open);
        WaitFor("Escape restores keyboard focus", () => FocusedButton(byId: true), id => id == DateButton);
        WaitFor("Escape preserves committed selection", () => Text(Id(DateButton)), name => name == Preset);
    }

    private void TabTo(string target, bool byId)
    {
        RequireForeground();
        for (var i = 0; i < 24 && FocusedButton(byId) != target; i++) Key(Tab);
        var actual = FocusedButton(byId);
        if (actual != target)
            throw new InvalidOperationException($"Tab could not reach {target}; focused button [{actual}].");
        Console.WriteLine($"FOCUS {target} hwnd=0x{_window:x}");
    }

    private string FocusedButton(bool byId)
    {
        var focus = AutomationElement.FocusedElement;
        return focus?.Current.ProcessId == app.Id && focus.Current.ControlType == ControlType.Button &&
               !focus.Current.IsOffscreen && !focus.Current.BoundingRectangle.IsEmpty
            ? (byId ? focus.Current.AutomationId : focus.Current.Name) : "";
    }

    private bool PickerOpen() => Find(AutomationElement.ClassNameProperty, "CalendarView")?.Current is
        { IsOffscreen: false, BoundingRectangle: { Width: > 0, Height: > 0 } };

    private AutomationElement? Id(string id) => Find(AutomationElement.AutomationIdProperty, id);

    private AutomationElement? Find(AutomationProperty property, string value) =>
        AutomationElement.FromHandle(_window).FindFirst(TreeScope.Descendants, new PropertyCondition(property, value));

    private static string Text(AutomationElement? element) => element?.Current.Name ?? "absent";

    private void Key(byte key)
    {
        RequireForeground();
        keybd_event(key, 0, 0, 0);
        keybd_event(key, 0, 2, 0);
        Thread.Sleep(200);
    }

    private void RequireForeground()
    {
        if (app.HasExited)
            throw new InvalidOperationException($"Screeny exited during the theme journey (exit code {app.ExitCode}).");
        GetWindowThreadProcessId(_window, out var pid);
        if (GetForegroundWindow() != _window || pid != app.Id)
            throw new InvalidOperationException($"Original Screeny window 0x{_window:x} is not in the foreground.");
    }

    private void RestoreForeground() =>
        WaitFor("foreground on the original Screeny window", TryRestoreForeground, hwnd => hwnd == _window);

    private nint TryRestoreForeground()
    {
        if (app.HasExited)
            throw new InvalidOperationException($"Screeny exited before foreground activation (exit code {app.ExitCode}).");
        GetWindowThreadProcessId(_window, out var pid);
        if (pid != app.Id)
            throw new InvalidOperationException("Screeny's original window was replaced.");
        var foreground = GetForegroundWindow();
        if (foreground == _window || foreground == 0 ||
            AutomationElement.FromHandle(foreground).Current.ClassName == "CoverWindowClass")
            return foreground;
        _activationRequests++;
        SetForegroundWindow(_window);
        if (GetForegroundWindow() == _window || PickerOpen() || !GetWindowRect(_window, out var frame))
            return GetForegroundWindow();
        var point = new Point(frame.Left + 40, frame.Top + 45);
        if (WindowFromPoint(point) == _window && SetCursorPos(point.X, point.Y) &&
            WindowFromPoint(point) == _window)
        {
            _recoveryClicks++;
            mouse_event(2, 0, 0, 0, 0);
            mouse_event(4, 0, 0, 0, 0);
        }
        return GetForegroundWindow();
    }

    private void BeginPhase(string phase)
    {
        _phase = phase;
        _activationRequests = 0;
        _recoveryClicks = 0;
    }

    private static void ApplyTheme(RegistryKey key, bool light)
    {
        foreach (var name in LightSettings) key.SetValue(name, light ? 1 : 0, RegistryValueKind.DWord);
        BroadcastTheme();
    }

    private static void BroadcastTheme() => SendMessageTimeout(0xffff, 0x001a, 0, "ImmersiveColorSet", 2, 400, out _);

    private static ContrastState ReadContrast()
    {
        var settings = new HighContrast { Size = (uint)Marshal.SizeOf<HighContrast>() };
        if (!SystemParametersInfo(0x0042, settings.Size, ref settings, 0))
            throw new InvalidOperationException($"Could not read native contrast: Win32={Marshal.GetLastWin32Error()}.");
        return new ContrastState(settings.Flags, Marshal.PtrToStringUni(settings.Scheme));
    }

    private static void SetContrast(ContrastState state)
    {
        var settings = new HighContrast
        {
            Size = (uint)Marshal.SizeOf<HighContrast>(),
            Flags = state.Flags,
            Scheme = state.Scheme is null ? 0 : Marshal.StringToHGlobalUni(state.Scheme)
        };
        try
        {
            if (!SystemParametersInfo(0x0043, settings.Size, ref settings, 3))
                throw new InvalidOperationException($"Could not apply native contrast [{state.Scheme}]: Win32={Marshal.GetLastWin32Error()}.");
        }
        finally { Marshal.FreeHGlobal(settings.Scheme); }
    }

    private static Palette ReadPalette()
    {
        var contrast = ReadContrast();
        return new Palette((contrast.Flags & ContrastOn) != 0, contrast.Scheme, FromBgr(GetSysColor(5)), FromBgr(GetSysColor(8)));
    }

    private static int FromBgr(uint color) =>
        Color.FromArgb((int)(color & 255), (int)((color >> 8) & 255), (int)((color >> 16) & 255)).ToArgb();

    private static string Hex(int argb) => $"#{argb & 0xffffff:X6}";

    private static double Contrast(int foreground, int background)
    {
        var a = Luminance(foreground);
        var b = Luminance(background);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static double Luminance(int color)
    {
        static double Linear(int component)
        {
            var srgb = (component & 255) / 255.0;
            return srgb <= 0.04045 ? srgb / 12.92 : Math.Pow((srgb + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(color >> 16) + 0.7152 * Linear(color >> 8) + 0.0722 * Linear(color);
    }

    private static T WaitFor<T>(string field, Func<T> observe, Func<T, bool> ready, int milliseconds = 8000)
    {
        var timer = Stopwatch.StartNew();
        string? found = null;
        do
        {
            try
            {
                var observed = observe();
                if (ready(observed)) return observed;
                found = observed?.ToString();
            }
            catch (ElementNotAvailableException ex) { found = ex.GetType().Name; }
            catch (COMException ex) { found = ex.GetType().Name; }
            Thread.Sleep(120);
        } while (timer.ElapsedMilliseconds < milliseconds);
        throw new InvalidOperationException($"{field} not observed after {milliseconds} ms; last observation [{found}].");
    }

    private sealed record ContrastState(uint Flags, string? Scheme);
    private sealed record Palette(bool Contrast, string? Scheme, int Surface, int Ink);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct HighContrast { public uint Size, Flags; public nint Scheme; }
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, nuint extra);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out Rect rect, int size);
    [DllImport("user32.dll")] private static extern uint GetSysColor(int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint param, ref HighContrast value, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeout(nint window, uint message, nuint wParam, string part, uint flags, uint timeout, out nuint result);
}
