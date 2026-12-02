using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;
using Screen = System.Windows.Forms.Screen;
using WRect = System.Windows.Rect;

internal sealed class Probe
{
    private readonly Process _app;
    private readonly Rectangle _area;
    private readonly string _out;
    private nint _window;
    private Size _normal;
    private string _stage = "startup";

    private Probe(Process app, Rectangle area, string output) => (_app, _area, _out) = (app, area, output);

    [MTAThread]
    private static int Main(string[] args)
    {
        Process? app = null;
        Probe? probe = null;
        var ok = false;
        try
        {
            Check(args.Length == 3 && new[] { "spring", "fall" }.Contains(args[2]), "arguments");
            _ = SetProcessDpiAwarenessContext(new nint(-4));
            var area = Screen.PrimaryScreen!.WorkingArea;
            Console.WriteLine($"DESKTOP workArea={area.Width}x{area.Height} screen={Screen.PrimaryScreen.Bounds.Width}x{Screen.PrimaryScreen.Bounds.Height} scenario={args[2]}");
            Check(area.Width >= 1000 && area.Height >= 650, "workingArea");
            Directory.CreateDirectory(args[1]);
            app = Process.Start(new ProcessStartInfo(Path.GetFullPath(args[0]))
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(args[0]))!
            })!;
            probe = new Probe(app, area, args[1]);
            probe.Observe(args[2]);
            ok = true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"STOP stage={probe?._stage ?? "preflight"} expected=native-DST-observation found={ex.Message}");
        }
        finally
        {
            if (app is not null)
            {
                try
                {
                    if (!app.HasExited)
                    {
                        app.Kill();
                        Check(app.WaitForExit(5000), "ownedProcessExit");
                    }
                    Console.WriteLine("CLEANUP ownedProcessStopped=true");
                }
                catch
                {
                    Console.WriteLine("STOP cleanup=ownedProcess");
                    ok = false;
                }
            }
        }
        return ok ? 0 : 1;
    }

    private void Observe(string scenario)
    {
        Start();
        _stage = "pause";
        Invoke(Id("TrackingStatusButton"));
        Wait(() => Text(Id("TrackingStatusText")) == "Paused", "paused");
        var today = Settle("Today");
        Console.WriteLine($"OBSERVE scenario={scenario} {today}");
        Scroll(0);
        var expectedHeadline = scenario == "spring" ? "50m 0s" : "1h 15m 0s";
        Console.WriteLine($"ASSERT headline expected={expectedHeadline} found={today.Headline}");
        var rect = ChartRect();
        _ = SetCursorPos(_area.Right - 4, _area.Top + _area.Height / 2);
        SaveChart(scenario, rect);
        AssertBars(scenario, rect);
        Check(today.Headline == expectedHeadline && today.Total == expectedHeadline,
            $"headline and summary expected={expectedHeadline} found={today.Headline}, {today.Total}");
        Console.WriteLine($"PASS {scenario} totals and hourly chart");
    }

    private void AssertBars(string scenario, WRect r)
    {
        var rect = new Rectangle((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height);
        using var bitmap = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap)) g.CopyFromScreen(rect.Location, Point.Empty, rect.Size);
        var bars = new List<(double Center, int Height)>();
        var current = 0;
        var first = 0;
        for (var x = 0; x <= bitmap.Width; x++)
        {
            var count = 0;
            if (x < bitmap.Width)
                for (var y = 0; y < bitmap.Height; y++)
                {
                    var c = bitmap.GetPixel(x, y);
                    if (c.R == 0 && c.G == 120 && c.B == 212) count++;
                }
            if (count > 2)
            {
                if (current == 0) first = x;
                current = Math.Max(current, count);
            }
            else if (current > 0) { bars.Add(((first + x - 1) / 2.0, current)); current = 0; }
        }
        var grid = new System.Collections.Generic.List<int>();
        Check(bitmap.Width >= 865 && bitmap.Height >= 110, "chartPixelGeometry");
        for (var y = 10; y < 110; y++)
        {
            var counts = new System.Collections.Generic.Dictionary<int, int>();
            for (var x = 0; x < bitmap.Width; x++)
            {
                var c = bitmap.GetPixel(x, y);
                if (c.R == c.G && c.G == c.B && c.R != 251)
                    counts[c.R] = counts.GetValueOrDefault(c.R) + 1;
            }
            if (counts.Values.Any(n => n >= bitmap.Width / 3)) grid.Add(y);
        }
        Check(grid.Count >= 2, "gridLines expected=at least two found=" + grid.Count);
        var gridHeight = grid[^1] - grid[0];
        var expected = scenario == "spring"
            ? new[] { ("00:00", 12), ("01:00", 10), ("03:00", 10), ("04:00", 18) }
            : new[] { ("00:00", 12), ("01:00 first", 10), ("01:00 second", 10), ("02:00", 25), ("04:00", 18) };
        var found = string.Join(", ", bars.Select(b => $"x={b.Center:0.0} height={b.Height}"));
        var wanted = string.Join(", ", expected.Select(b => $"{b.Item1}={b.Item2}m"));
        Console.WriteLine($"ASSERT {scenario} orderedSlots expected=[{wanted}] found=[{found}] gridHeight={gridHeight}");
        Check(bars.Count == expected.Length, $"hourSlots expected=[{wanted}] found=[{found}]");
        var spacing = (bars[^1].Center - bars[0].Center) / (bars.Count - 1);
        for (var i = 0; i < expected.Length; i++)
        {
            var height = gridHeight * expected[i].Item2 / 60.0;
            var center = bars[0].Center + i * spacing;
            Check(Math.Abs(bars[i].Height - height) <= 1.5 && Math.Abs(bars[i].Center - center) <= 2,
                $"hourSlot {expected[i].Item1} expected={expected[i].Item2}m center={center:0.0} height={height:0.0} found center={bars[i].Center:0.0} height={bars[i].Height}; all=[{found}]");
        }
    }

    private void SaveChart(string scenario, WRect r)
    {
        var rect = new Rectangle((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height);
        using var bitmap = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap)) g.CopyFromScreen(rect.Location, Point.Empty, rect.Size);
        bitmap.Save(Path.Combine(_out, scenario + "-chart.png"), ImageFormat.Png);
    }

    private void Scroll(double percent)
    {
        var dashboard = Id("HistoryDashboard");
        if (dashboard is not null && dashboard.TryGetCurrentPattern(ScrollPattern.Pattern, out var s) &&
            ((ScrollPattern)s).Current.VerticallyScrollable)
            ((ScrollPattern)s).SetScrollPercent(ScrollPattern.NoScroll, percent);
        Thread.Sleep(700);
    }

    private void Start()
    {
        Wait(() =>
        {
            _app.Refresh();
            _window = _app.MainWindowHandle;
            return _window != 0 && Owner(_window) == _app.Id && Text(Id("TrackingStatusText")) == "Active";
        }, "activeWindow", 30000);
        Check(GetWindowRect(_window, out var r), "windowRect");
        _normal = new Size(r.Right - r.Left, r.Bottom - r.Top);
        Console.WriteLine($"WINDOW defaultOuter={_normal.Width}x{_normal.Height} dpi={GetDpiForWindow(_window)}");
        Place(_normal.Width, _area.Height - 16);
    }

    private void Place(int width, int height)
    {
        ShowWindow(_window, 9);
        Check(SetWindowPos(_window, 0, _area.X + 8, _area.Y + 8, width, height, 0x0004), "setWindowPos");
        Wait(() =>
        {
            if (GetForegroundWindow() != _window) SetForegroundWindow(_window);
            return GetForegroundWindow() == _window;
        }, "placedForeground");
        Thread.Sleep(800);
        Check(GetWindowRect(_window, out var r), "windowRect");
        Console.WriteLine($"PLACE requested={width}x{height} actualOuter={r.Right - r.Left}x{r.Bottom - r.Top}");
    }

    private View Settle(string label)
    {
        View? previous = null;
        View? stable = null;
        Wait(() =>
        {
            var view = Read();
            var ready = Visible(Id("HistoryDashboard")) && !Visible(Id("HistoryStatus")) &&
                view.Label == label &&
                view.Headline is not null && view.Total is not null;
            var same = ready && previous is not null && previous == view;
            previous = view;
            if (same) stable = view;
            Thread.Sleep(500);
            return same;
        }, "stableDashboard", 15000);
        Thread.Sleep(1500);
        return stable!;
    }

    private View Read()
    {
        return new(Text(Id("DatePickerButton")), Text(Id("ChartTimeValue")), Text(Id("SummaryTitle")),
            Text(Id("TotalScreenTime")), Text(Id("DateDisplay")));
    }

    private void Invoke(AutomationElement? e)
    {
        object? pattern = null;
        Check(Visible(e) && e.Current.IsEnabled && e.TryGetCurrentPattern(InvokePattern.Pattern, out pattern), "invokable");
        ((InvokePattern)pattern).Invoke();
    }

    private AutomationElement Root() => AutomationElement.FromHandle(_window);
    private AutomationElement? Id(string id) =>
        Root().FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
    private static string? Text(AutomationElement? e) => e?.Current.Name;
    private static WRect Bounds(AutomationElement? e) => e?.Current.BoundingRectangle ?? WRect.Empty;
    private WRect ChartRect()
    {
        Scroll(0);
        var label = Bounds(Id("ChartTitleLabel"));
        var summary = Bounds(Id("SummaryTitle"));
        var window = Bounds(Root());
        var inset = label.Left - window.Left;
        var r = new WRect(label.Left, label.Bottom + 12, window.Right - inset - label.Left, summary.Top - 24 - label.Bottom);
        Console.WriteLine($"CHARTRECT x={r.X} y={r.Y} w={r.Width} h={r.Height}");
        Check(r is { Width: > 100, Height: > 100 }, "chartRect");
        return r;
    }
    private bool Visible([NotNullWhen(true)] AutomationElement? e) => e is not null && e.Current.ProcessId == _app.Id &&
        !e.Current.IsOffscreen && Bounds(e) is { Width: > 0, Height: > 0 };

    private static void Wait(Func<bool> test, string predicate, int ms = 8000)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            try { if (test()) return; }
            catch (ElementNotAvailableException) { }
            catch (COMException) { }
            Thread.Sleep(100);
        } while (timer.ElapsedMilliseconds < ms);
        throw new PredicateFailed(predicate);
    }

    private static void Check([DoesNotReturnIf(false)] bool condition, string predicate)
    {
        if (!condition) throw new PredicateFailed(predicate);
    }

    private static uint Owner(nint window)
    {
        GetWindowThreadProcessId(window, out uint pid);
        return pid;
    }

    private sealed record View(string? Label, string? Headline, string? Title, string? Total, string? Date)
    {
        public override string ToString() =>
            $"button=\"{Label}\" chart=\"{Headline}\" title=\"{Title}\" total=\"{Total}\" date=\"{Date}\"";
    }

    private sealed class PredicateFailed(string predicate) : Exception(predicate);

    [StructLayout(LayoutKind.Sequential)] private struct Native { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Native rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
}
