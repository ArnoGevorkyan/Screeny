using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using Forms = System.Windows.Forms;

internal sealed partial class Probe(Process app, string fixture, string db)
{
    private nint _window;
    private string _journey = "Save under a foreign write lock";

    [MTAThread]
    private static int Main(string[] args)
    {
        if (args is ["--target"])
        {
            var thread = new Thread(() =>
            {
                SetProcessDpiAwarenessContext(-4);
                using var form = new TargetForm
                {
                    Text = "Screeny synthetic save target", TopMost = true,
                    StartPosition = Forms.FormStartPosition.Manual, Left = 40, Top = 220, Width = 290, Height = 180
                };
                Forms.Application.Run(form);
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            return 0;
        }

        SetProcessDpiAwarenessContext(-4);
        using var app = Process.Start(new ProcessStartInfo(Path.GetFullPath(args[0]))
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(args[0]))!
        })!;
        var probe = new Probe(app, args[1], args[2]);
        try
        {
            if (args is [_, _, _, "--session-end" or "--session-end-timeout"])
                probe.RunSessionEnd(expires: args[3] == "--session-end-timeout");
            else
                probe.Run();
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"FAIL {probe._journey}: {ex.Message}");
            return 1;
        }
        finally { Stop(app); }
    }

    private void Run()
    {
        _window = Window(app);
        var area = Forms.Screen.PrimaryScreen?.WorkingArea
            ?? throw new InvalidOperationException("expected an interactive monitor, found none");
        Expect("window size", "positioned", SetWindowPos(_window, 0, area.Left + 8, area.Top + 8, 1000, area.Height - 16, 0x0004)
            ? "positioned" : "SetWindowPos failed");
        var neutralX = area.Left + 550;
        var neutralY = area.Top + 35;
        Foreground(_window, neutralX, neutralY);
        WaitFor("tracking status", "Active", Status, 30000);
        var statusButton = Id("TrackingStatusButton")!;
        Expect("status button name", "Active", statusButton.Current.Name);
        Expect("status button help", "Pause tracking", statusButton.Current.HelpText);
        var statusEvents = new ConcurrentQueue<string>();
        var liveRegionChanged = AutomationElementIdentifiers.LiveRegionChangedEvent;
        AutomationEventHandler onStatusChanged = (sender, _) =>
        {
            var status = (AutomationElement)sender;
            statusEvents.Enqueue(status.Cached.Name);
        };
        var cache = new CacheRequest();
        cache.Add(AutomationElement.NameProperty);
        using (cache.Activate())
            Automation.AddAutomationEventHandler(liveRegionChanged, statusButton, TreeScope.Element, onStatusChanged);

        void ExpectStatus(string text, string action, int timeout = 8000)
        {
            WaitFor("tracking status", text, Status, timeout);
            Expect("status button name", text, statusButton.Current.Name);
            Expect("status button help", action, statusButton.Current.HelpText);
            WaitFor("live status event", text, () => statusEvents.TryPeek(out var name) ? name : null);
            statusEvents.TryDequeue(out _);
        }

        Invoke(Id("TrackingStatusButton"), "Pause");
        ExpectStatus("Paused", "Resume tracking");
        Invoke(Id("TrackingStatusButton"), "Resume");
        ExpectStatus("Active", "Pause tracking");
        Thread.Sleep(1800);
        using (var hold = HoldLedger())
        {
            var output = hold.StandardOutput.ReadLineAsync();
            Expect("foreign SQLite writer", "HOLD reserved",
                output.Wait(10000) ? output.Result ?? "empty output" : "timed out");
            var initial = ReadLedger();
            Expect("initial synthetic seed", 1, initial.Seeds);
            Expect("initial target visits", 0, initial.Visits);
            Expect("initial ledger integrity", "ok", initial.Integrity);
            using var target = StartTarget();
            try
            {
                var targetWindow = Window(target);
                Foreground(targetWindow, 120, 280);
                var targetName = FileVersionInfo.GetVersionInfo(Path.Combine(AppContext.BaseDirectory, "Probe.exe")).ProductName;
                WaitFor("synthetic target displayed while still foreground", "listed", () =>
                {
                    Expect("active foreground target", targetWindow, GetForegroundWindow());
                    var names = Id("UsageListView")?.FindAll(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
                        .Cast<AutomationElement>().Select(item => item.Current.Name).ToArray() ?? [];
                    return names.Any(n => n.StartsWith("Probe,", StringComparison.OrdinalIgnoreCase) ||
                        !string.IsNullOrEmpty(targetName) && n.StartsWith(targetName + ",", StringComparison.OrdinalIgnoreCase))
                        ? "listed" : $"not listed ({string.Join(" | ", names)})";
                }, 18000);
                Expect("ledger while visit is open", initial, ReadLedger());
                Foreground(_window, neutralX, neutralY);
                ExpectStatus("Active · Saving delayed", "Pause tracking", 12000);
                Expect("ledger while save is delayed", initial, ReadLedger());
                Release(hold);
                Console.WriteLine("PASS Save delayed: Active → Saving delayed; unfinished and queued visits are not in SQLite");
            }
            finally
            {
                Stop(target);
                Stop(hold);
            }
        }

        WaitFor("queued target visit after lock release", "1 target visit, 1 finalized",
            () => { var rows = ReadLedger(); return $"{rows.Visits} target visit, {rows.Finished} finalized"; }, 15000);
        ExpectStatus("Active", "Pause tracking", 15000);
        var recovered = ReadLedger();
        Expect("recovered save", "1 seed, 1 target visit, 1 finalized, integrity ok",
            $"{recovered.Seeds} seed, {recovered.Visits} target visit, {recovered.Finished} finalized, integrity {recovered.Integrity}");
        Console.WriteLine($"PASS Save recovery: {recovered}");
        Invoke(Id("TrackingStatusButton"), "Pause");
        ExpectStatus("Paused", "Resume tracking");
        WaitFor("finalized Screeny visit after Pause", "saved",
            () => ReadLedger().Rows > recovered.Rows ? "saved" : "pending");
        var saved = ReadLedger();

        _journey = "Reset under a foreign write lock";
        using (var hold = HoldLedger())
        {
            var output = hold.StandardOutput.ReadLineAsync();
            Expect("foreign SQLite writer", "HOLD reserved",
                output.Wait(10000) ? output.Result ?? "empty output" : "timed out");
            TrayCommand(1003, "Delete all data…");
            WaitFor("Reset confirmation", "Delete current usage history?",
                () => Named(ControlType.Text, "Delete current usage history?")?.Current.Name);
            using var stop = new CancellationTokenSource();
            var heartbeat = Task.Run(() => MeasureHeartbeat(stop.Token));
            var timer = Stopwatch.StartNew();
            try
            {
                Invoke(Named(ControlType.Button, "Delete"), "Delete");
                WaitFor("Reset result title", "Deletion failed", () =>
                    new[] { "Deletion failed", "Current usage history deleted", "Error" }
                        .FirstOrDefault(label => Named(ControlType.Text, label) is not null), 55000);
                WaitFor("Reset result message", "Could not clear the database.",
                    () => Named(ControlType.Text, "Could not clear the database.")?.Current.Name);
            }
            finally { stop.Cancel(); }
            var (samples, longestStall) = heartbeat.GetAwaiter().GetResult();
            if (samples < 20 || longestStall >= 1000)
                throw new InvalidOperationException($"Reset window responsiveness: expected ≥20 WM_NULL samples and <1000 ms longest stall, found {samples} samples, {longestStall} ms");
            if (timer.ElapsedMilliseconds < 25000)
                throw new InvalidOperationException($"Reset lock timeout: expected at least 25000 ms, found {timer.ElapsedMilliseconds} ms");
            Expect("ledger after rejected Reset", saved, ReadLedger());
            Invoke(Named(ControlType.Button, "OK"), "OK");
            WaitFor("Reset dialog after dismissal", "closed",
                () => Named(ControlType.Text, "Deletion failed") is null ? "closed" : "open");
            Release(hold);
            Console.WriteLine($"PASS Reset: Deletion failed; all rows unchanged; {samples} WM_NULL samples, longest stall {longestStall} ms");
        }

        _journey = "Saving status accessibility";
        SetSaveRefusal("refuse");
        using (var target = StartTarget())
        {
            try
            {
                var targetWindow = Window(target);
                Foreground(_window, neutralX, neutralY);
                Invoke(statusButton, "Resume");
                ExpectStatus("Active", "Pause tracking");
                Thread.Sleep(1800);
                Foreground(targetWindow, 120, 280);
                ExpectStatus("Active · Some usage not saved", "Pause tracking");
                Foreground(_window, neutralX, neutralY);
                Invoke(statusButton, "Pause");
                ExpectStatus("Paused · Some usage not saved", "Resume tracking");
            }
            finally { Stop(target); }
        }
        Expect("extra live status events", 0, statusEvents.Count);
        Automation.RemoveAutomationEventHandler(liveRegionChanged, statusButton, onStatusChanged);
        Console.WriteLine("PASS status accessibility: matching names, action help and one polite live event per change");

        _journey = "Tray Exit";
        TrayCommand(1002, "Exit");
        if (!app.WaitForExit(12000))
            throw new InvalidOperationException("tray Exit: expected Screeny process to exit within 12 seconds, found it still running");
        Expect("Screeny process exit code", 0, app.ExitCode);
        Expect("ledger after tray Exit", saved, ReadLedger());
        Console.WriteLine($"PASS tray Exit: rows unchanged, integrity {saved.Integrity}");

        _journey = "Reset current usage history";
        SetSaveRefusal("allow");
        using var resetApp = Process.Start(app.StartInfo)!;
        try { new Probe(resetApp, fixture, db).ResetSuccessfully(); }
        finally { Stop(resetApp); }
    }

    private void ResetSuccessfully()
    {
        _window = Window(app);
        WaitFor("tracking status", "Active", Status, 30000);
        Invoke(Id("TrackingStatusButton"), "Pause");
        WaitFor("tracking status", "Paused", Status);

        var logPath = Path.Combine(Path.GetDirectoryName(db)!, "app_log.txt");
        var logBefore = File.ReadAllText(logPath);
        Expect("diagnostic log before Reset is nonempty", true, logBefore.Length > 0);
        const string confirmationCopy = "You can't undo this. Screeny keeps its diagnostic logs.";
        const string successCopy = "Screeny kept its diagnostic logs.";
        TrayCommand(1003, "Delete all data…");
        WaitFor("Reset confirmation title", "Delete current usage history?",
            () => Named(ControlType.Text, "Delete current usage history?")?.Current.Name);
        WaitFor("Reset confirmation copy", confirmationCopy, () => Named(ControlType.Text, confirmationCopy)?.Current.Name);
        Invoke(Named(ControlType.Button, "Delete"), "Delete");
        WaitFor("Reset success title", "Current usage history deleted",
            () => Named(ControlType.Text, "Current usage history deleted")?.Current.Name, 15000);
        WaitFor("Reset success copy", successCopy, () => Named(ControlType.Text, successCopy)?.Current.Name);
        var remaining = ReadLedger();
        Expect("current ledger rows", 0, remaining.Rows);
        Expect("current ledger integrity", "ok", remaining.Integrity);
        Expect("prior diagnostic log entries kept", true, File.ReadAllText(logPath).StartsWith(logBefore, StringComparison.Ordinal));
        Invoke(Named(ControlType.Button, "OK"), "OK");
        Console.WriteLine("PASS Reset: both dialogs describe current usage history; ledger empty and diagnostic log entries kept");
    }

    private static Process StartTarget() =>
        Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Probe.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "--target" }
        })!;

    private Process StartPython(string mode, bool hold = false) =>
        Process.Start(new ProcessStartInfo("python")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = hold, RedirectStandardOutput = true,
            ArgumentList = { "-I", "-B", fixture, mode, db }
        })!;

    private Process HoldLedger() => StartPython("hold", hold: true);

    private void SetSaveRefusal(string mode)
    {
        using var fixtureProcess = StartPython(mode);
        if (!fixtureProcess.WaitForExit(7000))
        {
            Stop(fixtureProcess);
            throw new InvalidOperationException($"SQLite fixture '{mode}' did not finish");
        }
        Expect($"SQLite fixture '{mode}'", 0, fixtureProcess.ExitCode);
    }

    private static void Release(Process hold)
    {
        hold.StandardInput.Close();
        if (!hold.WaitForExit(10000))
            throw new InvalidOperationException("foreign lock release: expected Python holder to exit, found it still running");
        Expect("foreign lock holder exit", 0, hold.ExitCode);
    }

    private Snapshot ReadLedger()
    {
        using var process = StartPython("snapshot");
        var output = process.StandardOutput.ReadToEndAsync();
        try
        {
            if (!process.WaitForExit(7000))
                throw new InvalidOperationException("SQLite readback: expected a snapshot within 7 seconds, found a timeout");
            Expect("SQLite reader exit", 0, process.ExitCode);
            return JsonSerializer.Deserialize<Snapshot>(output.GetAwaiter().GetResult())!;
        }
        finally { Stop(process); }
    }

    private (int Samples, long LongestStall) MeasureHeartbeat(CancellationToken cancellation)
    {
        var timer = Stopwatch.StartNew();
        var samples = 0;
        long? failStart = null;
        long longest = 0;
        while (!cancellation.IsCancellationRequested)
        {
            var at = timer.ElapsedMilliseconds;
            if (SendMessageTimeout(_window, 0, 0, 0, 0x0002, 100, out _) == 0)
                failStart ??= at;
            else if (failStart is { } first)
            {
                longest = Math.Max(longest, at - first);
                failStart = null;
            }
            samples++;
            Thread.Sleep(30);
        }
        return (samples, Math.Max(longest, failStart is { } open ? timer.ElapsedMilliseconds - open : 0));
    }

    private void TrayCommand(uint command, string label)
    {
        var explorer = Owner(GetShellWindow());
        if (explorer == 0)
            throw new InvalidOperationException("tray icon: expected an Explorer shell, found no shell window");
        var found = "no focus";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            Key(27);
            Key(66, 91);
            Thread.Sleep(350);
            var overflow = false;
            for (var index = 0; index < 12; index++)
            {
                var focus = AutomationElement.FocusedElement?.Current;
                var name = focus?.Name ?? "";
                found = name;
                if (focus?.ProcessId != explorer || name == "Start") break;
                if (name == "Screeny" || name.StartsWith("Screeny -", StringComparison.Ordinal))
                {
                    Expect("paused tray icon name", "Screeny", name);
                    Key(121, 16);
                    nint menu = 0;
                    WaitFor("tray popup owner", app.Id.ToString(), () =>
                    {
                        menu = FindWindow("#32768", null);
                        return IsWindowVisible(menu) ? Owner(menu).ToString() : "no visible popup";
                    });
                    ClickMenu(menu, command, label);
                    return;
                }
                if (!overflow && (name.Contains("hidden", StringComparison.OrdinalIgnoreCase) ||
                                  name.Contains("overflow", StringComparison.OrdinalIgnoreCase)))
                {
                    Key(13);
                    overflow = true;
                    Thread.Sleep(250);
                }
                else Key(39);
            }
            Thread.Sleep(900);
        }
        throw new InvalidOperationException($"tray icon: expected Screeny in Explorer's notification area, found focus [{found}]");
    }

    private static void ClickMenu(nint popup, uint command, string label)
    {
        var menu = new MenuInfo { Size = Marshal.SizeOf<MenuInfo>() };
        if (!GetMenuBarInfo(popup, -4, 0, ref menu))
            throw new InvalidOperationException($"tray menu: expected native item [{label}], found no menu metadata");
        for (var index = 0; index < GetMenuItemCount(menu.Menu); index++)
        {
            if (GetMenuItemID(menu.Menu, index) != command) continue;
            var title = new StringBuilder(128);
            GetMenuString(menu.Menu, (uint)index, title, title.Capacity, 0x0400);
            Expect("tray command label", label, title.ToString());
            if (!GetMenuItemRect(0, menu.Menu, (uint)index, out var bounds))
                throw new InvalidOperationException($"tray menu: expected bounds for [{label}], found none");
            Click(popup, (bounds.Left + bounds.Right) / 2, (bounds.Top + bounds.Bottom) / 2);
            return;
        }
        throw new InvalidOperationException($"tray menu: expected native item [{label}], found no matching command");
    }

    private static nint Window(Process process)
    {
        nint hwnd = 0;
        WaitFor("owned native window", process.Id.ToString(), () =>
        {
            process.Refresh();
            hwnd = process.MainWindowHandle;
            return Owner(hwnd).ToString();
        }, 30000);
        return hwnd;
    }

    private static void Foreground(nint hwnd, int x, int y)
    {
        if (GetForegroundWindow() != hwnd && GetAncestor(WindowFromPoint(new Point(x, y)), 2) != hwnd)
            SetForegroundWindow(hwnd);
        Click(hwnd, x, y, allowChild: true);
        WaitFor("foreground window", hwnd.ToString(), () => GetForegroundWindow().ToString());
    }

    private static void Click(nint expected, int x, int y, bool allowChild = false)
    {
        var hit = WindowFromPoint(new Point(x, y));
        Expect("click target window", expected, allowChild ? GetAncestor(hit, 2) : hit);
        SetCursorPos(x, y);
        Thread.Sleep(80);
        hit = WindowFromPoint(new Point(x, y));
        Expect("click target after moving pointer", expected, allowChild ? GetAncestor(hit, 2) : hit);
        mouse_event(0x0002, 0, 0, 0, 0);
        mouse_event(0x0004, 0, 0, 0, 0);
    }

    private static void Key(byte key, byte modifier = 0)
    {
        if (modifier != 0) keybd_event(modifier, 0, 0, 0);
        keybd_event(key, 0, 0, 0);
        keybd_event(key, 0, 2, 0);
        if (modifier != 0) keybd_event(modifier, 0, 2, 0);
        Thread.Sleep(150);
    }

    private string? Status() => Id("TrackingStatusText")?.Current.Name;
    private AutomationElement? Id(string id) => Find(new PropertyCondition(AutomationElement.AutomationIdProperty, id));
    private AutomationElement? Named(ControlType control, string label) => Find(new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, control),
        new PropertyCondition(AutomationElement.NameProperty, label)));
    private AutomationElement? Find(Condition condition) =>
        AutomationElement.FromHandle(_window).FindFirst(TreeScope.Descendants, condition);

    private static void Invoke(AutomationElement? element, string name)
    {
        if (element is null || !element.Current.IsEnabled || element.Current.IsOffscreen ||
            !element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
            throw new InvalidOperationException($"expected an enabled, visible [{name}] invoke target, found none");
        ((InvokePattern)pattern).Invoke();
    }

    private static void WaitFor(string field, string expected, Func<string?> observe, int ms = 8000)
    {
        var timer = Stopwatch.StartNew();
        string? found = null;
        do
        {
            try
            {
                found = observe();
                if (found == expected) return;
            }
            catch (ElementNotAvailableException ex) { found = ex.GetType().Name; }
            catch (COMException ex) { found = ex.GetType().Name; }
            Thread.Sleep(100);
        } while (timer.ElapsedMilliseconds < ms);
        throw new InvalidOperationException($"{field}: expected [{expected}], found [{found ?? "absent"}] after {ms} ms");
    }

    private static void Expect<T>(string field, T expected, T found)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, found))
            throw new InvalidOperationException($"{field}: expected [{expected}], found [{found}]");
    }

    private static void Stop(Process process)
    {
        if (process.HasExited) return;
        process.Kill();
        Expect("owned process cleanup", true, process.WaitForExit(5000));
    }

    private static int Owner(nint hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid;
    }

    private sealed class TargetForm : Forms.Form
    {
        protected override bool ShowWithoutActivation => true;
    }

    private sealed record Snapshot(int Rows, string Hash, int Seeds, int Visits, int Finished, string Integrity);
    [StructLayout(LayoutKind.Sequential)] private readonly record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MenuInfo { public int Size; public Rect Bounds; public nint Menu, Window; public int FocusBits; }

    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string cls, string? title);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool GetMenuBarInfo(nint window, int objectId, int item, ref MenuInfo info);
    [DllImport("user32.dll")] private static extern int GetMenuItemCount(nint menu);
    [DllImport("user32.dll")] private static extern uint GetMenuItemID(nint menu, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetMenuString(nint menu, uint item, StringBuilder title, int capacity, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMenuItemRect(nint window, nint menu, uint index, out Rect bounds);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, nint extra);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nint extra);
    [DllImport("user32.dll")] private static extern nint SendMessageTimeout(nint window, uint message, nint w, nint l, uint flags, uint timeout, out nint result);
}
