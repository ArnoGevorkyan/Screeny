using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;
using Screen = System.Windows.Forms.Screen;

internal static class Probe
{
    private const string Active = "Active · History damaged; not saving";
    private const string Paused = "Paused · History damaged; not saving";
    private const string Guidance = "Screeny kept your damaged history file. Quit Screeny before moving the file or restoring a backup.";
    private const string Warning = "Usage history database is damaged. The file was kept in place; usage cannot be saved.";

    [MTAThread]
    private static int Main(string[] args)
    {
        SetProcessDpiAwarenessContext(-4);
        for (int launch = 1; launch <= 2; launch++)
        {
            using var app = Process.Start(new ProcessStartInfo(args[0])
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(args[0])!
            })!;
            try
            {
                nint window = 0;
                WaitFor("owned window", () =>
                {
                    app.Refresh();
                    window = app.MainWindowHandle;
                    GetWindowThreadProcessId(window, out var owner);
                    return owner == app.Id ? "owned window" : $"window owner {owner}";
                });
                var root = AutomationElement.FromHandle(window);
                AutomationElement? Find(AutomationProperty property, string value) =>
                    root.FindFirst(TreeScope.Descendants, new PropertyCondition(property, value));
                AutomationElement? Status() => Find(AutomationElement.AutomationIdProperty, "TrackingStatusText");
                WaitFor(Active, () => Status()?.Current.Name);
                WaitFor(Guidance, () => Find(AutomationElement.NameProperty, Guidance)?.Current.Name);
                WaitFor($"{launch} damage log entries", () => File.Exists(args[1])
                    ? $"{File.ReadLines(args[1]).Count(line => line.EndsWith(Warning, StringComparison.Ordinal))} damage log entries"
                    : "no log file");
                if (launch == 1)
                {
                    var area = Screen.PrimaryScreen!.WorkingArea;
                    ShowWindow(window, 9);
                    if (!SetWindowPos(window, 0, area.Left + 8, area.Top + 8, Math.Min(1000, area.Width - 16),
                        Math.Min(600, area.Height - 16), 0x0004))
                        throw new InvalidOperationException("Screeny window could not be positioned for capture.");
                    WaitFor("Screeny foreground", () =>
                    {
                        if (GetForegroundWindow() != window) SetForegroundWindow(window);
                        return GetForegroundWindow() == window ? "Screeny foreground" : "another window";
                    });
                    var status = Status()!.Current.BoundingRectangle;
                    var guidance = Find(AutomationElement.NameProperty, Guidance)!.Current.BoundingRectangle;
                    status.Union(guidance);
                    var crop = Rectangle.Round(new RectangleF((float)status.X, (float)status.Y, (float)status.Width, (float)status.Height));
                    if (!area.Contains(crop) || crop.IsEmpty)
                        throw new InvalidOperationException("The damage warning was outside the visible desktop.");
                    using var image = new Bitmap(crop.Width, crop.Height);
                    using (var graphics = Graphics.FromImage(image))
                        graphics.CopyFromScreen(crop.Location, Point.Empty, crop.Size);
                    image.Save(args[2], ImageFormat.Png);

                    Thread.Sleep(1200);
                    var button = Find(AutomationElement.AutomationIdProperty, "TrackingStatusButton")!;
                    ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                    WaitFor(Paused, () => Status()?.Current.Name);
                    Thread.Sleep(1000);
                    if (Status()?.Current.Name != Paused)
                        throw new InvalidOperationException($"Expected {Paused} after stopping tracking, observed {Status()?.Current.Name}.");
                }
                Console.WriteLine($"PASS damaged history launch {launch}: warning, guidance and diagnostic entry");
            }
            finally
            {
                if (!app.HasExited)
                {
                    app.Kill();
                    if (!app.WaitForExit(5000))
                        throw new InvalidOperationException("Owned Screeny process did not exit.");
                }
            }
        }
        return 0;
    }

    private static void WaitFor(string expected, Func<string?> observe)
    {
        var timer = Stopwatch.StartNew();
        string? observed = null;
        do
        {
            try { observed = observe(); }
            catch (ElementNotAvailableException) { observed = null; }
            catch (IOException) { observed = null; }
            if (observed == expected) return;
            Thread.Sleep(150);
        }
        while (timer.ElapsedMilliseconds < 30000);
        throw new InvalidOperationException($"Expected [{expected}], observed [{observed ?? "nothing"}].");
    }

    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
}
