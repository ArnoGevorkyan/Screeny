using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;
using Screen = System.Windows.Forms.Screen;

internal sealed class Probe(Process app)
{
    private nint _window;
    private string _journey = "Dashboard startup";

    [MTAThread]
    private static int Main(string[] args)
    {
        SetProcessDpiAwarenessContext(-4);
        using var app = Process.Start(new ProcessStartInfo(Path.GetFullPath(args[0]))
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(args[0]))!
        })!;
        var probe = new Probe(app);
        try
        {
            probe.Run(args[1], args[2], args[3]);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAIL {probe._journey}: {ex.Message}");
            return 1;
        }
        finally
        {
            if (!app.HasExited)
            {
                app.Kill();
                if (!app.WaitForExit(5000))
                    throw new InvalidOperationException("Dashboard cleanup: expected owned process to exit, found it still running");
            }
        }
    }

    private void Run(string fixture, string db, string output)
    {
        WaitFor("Screeny window", "an owned native window", () =>
        {
            app.Refresh();
            _window = app.MainWindowHandle;
            GetWindowThreadProcessId(_window, out var pid);
            return pid == app.Id ? "an owned native window" : $"window owner {pid}";
        }, 30000);
        var area = Screen.PrimaryScreen?.WorkingArea ?? Rectangle.Empty;
        if (area.Width < 1000 || area.Height < 650)
            throw new InvalidOperationException($"expected at least 1000x650 desktop, found {area.Width}x{area.Height}");
        ShowWindow(_window, 9);
        if (!SetWindowPos(_window, 0, area.X + 8, area.Y + 8, 1000, area.Height - 16, 0x0004))
            throw new InvalidOperationException($"expected Screeny window to be positioned, found Win32 error {Marshal.GetLastWin32Error()}");
        WaitFor("foreground window", _window.ToString(), () =>
        {
            if (GetForegroundWindow() != _window) SetForegroundWindow(_window);
            return GetForegroundWindow().ToString();
        });
        WaitFor("tracking status", "Active", () => Text(Id("TrackingStatusText")), 30000);
        Invoke(Id("TrackingStatusButton"), "Pause");
        WaitFor("tracking status", "Paused", () => Text(Id("TrackingStatusText")));
        var reports = ReadLedger(fixture, db);

        foreach (var report in reports.Where(report => !report.Label.EndsWith(" first day", StringComparison.Ordinal)))
        {
            _journey = report.Label switch
            {
                "Today" => "ARN-226 Today with an eight-hour away visit",
                "Yesterday" => "Yesterday and visits over 16h",
                _ => report.Label
            };
            SelectPreset(report.Label);

            var title = report.Ranked ? "Screen Time Summary" : "Daily Screen Time Summary";
            var total = FormatDuration(report.Seconds);
            var expected = $"{report.Label} | {FormatDate(report)} | {title} | chart={total} | summary={total}";
            WaitFor("dashboard versus SQLite", expected, () =>
                $"{Text(Id("DatePickerButton"))} | {Text(Id("DateDisplay"))} | {Text(Id("SummaryTitle"))} | " +
                $"chart={Text(Id("ChartTimeValue"))} | summary={Text(Id("TotalScreenTime"))}", 15000);
            var idle = report.IdleSeconds >= 5 ? FormatDuration(report.IdleSeconds) : "hidden";
            WaitFor("Idle subtotal versus SQLite", idle, () =>
            {
                var value = Id("IdleTimeValue");
                return Visible(value) ? Text(value) : "hidden";
            });
            var top = report.MostUsed;
            WaitFor("Most Used versus top active SQLite app", $"{top.Name}, {FormatDuration(top.Seconds)}", () =>
                $"{Text(Id("MostUsedApp"))}, {Text(Id("MostUsedAppTime"))}");

            if (report.Ranked)
            {
                WaitFor("Daily Average on days with active usage", FormatDuration(report.AverageSeconds), () =>
                    Text(Id("DailyAverage")));
                var ordered = string.Join(" | ", report.Apps.Select(a => $"{a.Name}, {FormatDuration(a.Seconds)}"));
                WaitFor("range list mode", "Time by app", () =>
                    Id("RangeListMode")?.GetCurrentPattern(SelectionPattern.Pattern) is SelectionPattern selection
                        ? Text(selection.Current.GetSelection().SingleOrDefault()) : "absent");
                WaitFor("ranked apps versus SQLite", ordered, ReadRows);
                Console.WriteLine($"PASS {_journey} ranking: {ordered}");
            }
            Console.WriteLine($"PASS {_journey}: {expected} | idle={idle}");
            if (report.Label == "Today")
                CheckAppListLayout(report, area, output);
        }

        foreach (var range in reports.Where(report => report.Label is "Last 7 days" or "Last 30 days"))
        {
            var first = reports.Single(report => report.Label == range.Label + " first day");
            CheckPresetFirstDay(range, first, "Done", keyboard: false, output);
            CheckPresetFirstDay(range, first, "Done", keyboard: true);
            CheckPresetFirstDay(range, first, "Cancel", keyboard: false);
        }

        _journey = "ARN-237 hourly chart accessibility";
        SelectPreset("Yesterday");
        CheckDashboard(reports.Single(report => report.Label == "Yesterday"), "Yesterday");
        WaitFor("hourly usage exposed to assistive technology",
            "midnight=50m | 7 PM=35m | 9 PM=not exposed", ReadHourlyBuckets);
        SelectPreset("Last 7 days");
        CheckDashboard(reports.Single(report => report.Label == "Last 7 days"), "Last 7 days");
        WaitFor("hourly usage cleared for a date range",
            "midnight=not exposed | 7 PM=not exposed | 9 PM=not exposed", ReadHourlyBuckets);
        Console.WriteLine($"PASS {_journey}: midnight=50m | 7 PM=35m | 9 PM away bar not exposed; cleared in range view");

        string ReadHourlyBuckets()
        {
            var dashboard = AutomationElement.FromHandle(_window);
            var names = dashboard.FindAll(TreeScope.Descendants, Automation.ContentViewCondition)
                .Cast<AutomationElement>().Where(Visible).Select(Text).ToArray();
            string Bucket(string hour, string duration) => names.Any(name =>
                Regex.IsMatch(name, $@"{hour}[^\d\r\n]{{0,16}}{duration}\s*(?:m\b|min)", RegexOptions.IgnoreCase))
                ? duration + "m" : "not exposed";
            return $"midnight={Bucket(@"\b(?:12\s*AM|00:00|midnight)\b", "50")} | " +
                $"7 PM={Bucket(@"\b(?:7\s*PM|19:00)\b", "35")} | 9 PM={Bucket(@"\b(?:9\s*PM|21:00)\b", "30")}";
        }

        CheckRangeListSortLayout(area, output);
        CheckMostUsedLayout(reports, area, output);
    }

    private void CheckMostUsedLayout(Report[] reports, Rectangle area, string output)
    {
        _journey = "ARN-134 Most Used at minimum window width";
        var dpi = GetDpiForWindow(_window);
        if (dpi == 0 || !SetWindowPos(_window, 0, area.X + 8, area.Y + 8,
            600 * (int)dpi / 96, 450 * (int)dpi / 96, 0x0004))
            throw new InvalidOperationException("could not resize the owned Screeny window");

        double shortNameHeight = 0;
        foreach (var label in new[] { "Today", "Yesterday" })
        {
            var report = reports.Single(report => report.Label == label);
            SelectPreset(label);
            CheckDashboard(report, label);
            var top = report.MostUsed;
            var expectedTime = FormatDuration(top.Seconds);
            WaitFor("full Most Used name and duration versus SQLite", $"{top.Name} | {expectedTime}", () =>
                $"{Text(Id("MostUsedApp"))} | {Text(Id("MostUsedAppTime"))}");

            var dashboard = Id("HistoryDashboard")!;
            if (dashboard.TryGetCurrentPattern(ScrollPattern.Pattern, out var pattern) &&
                ((ScrollPattern)pattern).Current.VerticallyScrollable)
                ((ScrollPattern)pattern).SetScrollPercent(ScrollPattern.NoScroll, 40);

            WaitFor("Most Used name in the dashboard viewport", "visible", () =>
                ObserveMostUsedBounds("MostUsedApp"));
            try
            {
                WaitFor($"{label} Most Used duration {expectedTime} in the dashboard viewport", "visible", () =>
                    ObserveMostUsedBounds("MostUsedAppTime"));
                var nameHeight = Id("MostUsedApp")!.Current.BoundingRectangle.Height;
                if (label == "Today")
                    shortNameHeight = nameHeight;
                else if (Math.Abs(nameHeight - shortNameHeight) > 1)
                    throw new InvalidOperationException($"expected a single-line app name of height {shortNameHeight}, found height {nameHeight}");
                Console.WriteLine($"PASS {_journey}: {label}, {top.Name.Length} characters on one line, {expectedTime} visible");
            }
            finally
            {
                if (label == "Yesterday")
                {
                    if (GetForegroundWindow() != _window ||
                        DwmGetWindowAttribute(_window, 9, out var frame, Marshal.SizeOf<WindowFrame>()) != 0)
                        throw new InvalidOperationException("could not capture the foreground Screeny window");
                    var bounds = Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom);
                    if (!area.Contains(bounds))
                        throw new InvalidOperationException($"Screeny frame is outside the desktop: {bounds}");
                    using var image = new Bitmap(bounds.Width, bounds.Height);
                    using var graphics = Graphics.FromImage(image);
                    graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
                    image.Save(Path.Combine(output, "most-used.png"), System.Drawing.Imaging.ImageFormat.Png);
                }
            }
        }
    }

    private string ObserveMostUsedBounds(string id)
    {
        var element = Id(id);
        var rect = element?.Current.BoundingRectangle ?? System.Windows.Rect.Empty;
        var viewport = Id("HistoryDashboard")?.Current.BoundingRectangle ?? System.Windows.Rect.Empty;
        return Visible(element) && viewport.Contains(rect) ? "visible" : $"bounds={rect}, viewport={viewport}";
    }

    private void CheckAppListLayout(Report today, Rectangle area, string output)
    {
        var shortApp = today.Apps.Single(a => a.Name == "Journey Editor");
        var longApp = today.Apps.Single(a => a.Name.StartsWith("Journey Browser ", StringComparison.Ordinal));
        foreach (var width in new[] { 1000, 600 })
        {
            _journey = $"ARN-243 app list at {width}px";
            if (!SetWindowPos(_window, 0, area.X + 8, area.Y + 8, width, area.Height - 16, 0x0004))
                throw new InvalidOperationException($"could not resize Screeny: Win32 error {Marshal.GetLastWin32Error()}");

            var dashboard = Id("HistoryDashboard")!;
            if (dashboard.TryGetCurrentPattern(ScrollPattern.Pattern, out var pattern) &&
                ((ScrollPattern)pattern).Current.VerticallyScrollable)
                ((ScrollPattern)pattern).SetScrollPercent(ScrollPattern.NoScroll, 100);

            var viewport = dashboard.Current.BoundingRectangle;
            var list = Id("UsageListView")!;
            var measured = "";
            try
            {
                WaitFor("visible app list with space and aligned durations", "pass", () =>
                {
                    var column = Bounds("Duration");
                    var name = Bounds(longApp.Name);
                    var longTime = Bounds(FormatDuration(longApp.Seconds));
                    var shortTime = Bounds(FormatDuration(shortApp.Seconds));
                    if (column.IsEmpty || name.IsEmpty || longTime.IsEmpty || shortTime.IsEmpty)
                        return $"missing header or row: header={column}, name={name}, long duration={longTime}, short duration={shortTime}";

                    var listBounds = list.Current.BoundingRectangle;
                    var trailing = listBounds.Right - longTime.Left;
                    var gap = longTime.Left - name.Right;
                    var used = name.Width / (longTime.Left - name.Left);
                    var alignment = Math.Max(Math.Abs(column.Left - longTime.Left), Math.Abs(shortTime.Left - longTime.Left));
                    measured = FormattableString.Invariant($"list={listBounds.Width:F0}px, duration inset={trailing:F0}px, name fills {used:P0}, name gap={gap:F0}px, alignment error={alignment:F0}px");
                    return trailing <= listBounds.Width / 4 && used >= 0.75 && gap >= 8 && alignment <= 1 ? "pass" : measured;
                });
                Console.WriteLine($"PASS {_journey}: {measured}");
            }
            finally
            {
                CaptureAppList(list, viewport, area, Path.Combine(output, $"app-list-{width}.png"));
            }

            System.Windows.Rect Bounds(string text)
            {
                var element = list.FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.NameProperty, text),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)));
                var rect = element?.Current.BoundingRectangle ?? System.Windows.Rect.Empty;
                return Visible(element) && viewport.Contains(rect) ? rect : System.Windows.Rect.Empty;
            }
        }

        if (!SetWindowPos(_window, 0, area.X + 8, area.Y + 8, 1000, area.Height - 16, 0x0004))
            throw new InvalidOperationException($"could not restore Screeny width: Win32 error {Marshal.GetLastWin32Error()}");
        if (Id("HistoryDashboard")?.TryGetCurrentPattern(ScrollPattern.Pattern, out var reset) == true &&
            ((ScrollPattern)reset).Current.VerticallyScrollable)
            ((ScrollPattern)reset).SetScrollPercent(ScrollPattern.NoScroll, 0);
    }

    private void CheckRangeListSortLayout(Rectangle area, string output)
    {
        var dpi = GetDpiForWindow(_window);
        if (dpi == 0)
            throw new InvalidOperationException("could not read the Screeny window DPI");
        var scale = dpi / 96.0;
        const double cardContentInset = 13;
        const double comboBoxHighlightOutset = 4;
        foreach (var width in new[] { 1000, 600 })
        {
            _journey = $"ARN-244 range list sort at {width}px";
            var screenWidth = (int)Math.Round(width * scale);
            if (!SetWindowPos(_window, 0, area.X + 8, area.Y + 8, screenWidth, area.Height - 16, 0x0004))
                throw new InvalidOperationException($"could not resize Screeny: Win32 error {Marshal.GetLastWin32Error()}");

            var dashboard = Id("HistoryDashboard")!;
            if (dashboard.TryGetCurrentPattern(ScrollPattern.Pattern, out var pattern) &&
                ((ScrollPattern)pattern).Current.VerticallyScrollable)
                ((ScrollPattern)pattern).SetScrollPercent(ScrollPattern.NoScroll, 100);

            var list = Id("UsageListView")!;
            var measured = "";
            try
            {
                WaitFor("visible range list sort at the card content edge", "pass", () =>
                {
                    if (!GetWindowRect(_window, out var frame) || frame.Right - frame.Left != screenWidth)
                        return $"window width={frame.Right - frame.Left}px, expected {screenWidth}px";
                    var sort = Id("RangeListMode");
                    if (!Visible(sort) || Text(sort) != "Application list view")
                        return $"sort is hidden or named [{Text(sort)}]";
                    var bounds = sort!.Current.BoundingRectangle;
                    var card = list.Current.BoundingRectangle;
                    var visibleCard = System.Windows.Rect.Intersect(card, dashboard.Current.BoundingRectangle);
                    if (!visibleCard.Contains(bounds))
                        return $"sort={bounds} is not within the visible app list={visibleCard}";

                    var contentRight = card.Right - cardContentInset * scale;
                    var sortRight = bounds.Right - comboBoxHighlightOutset * scale;
                    measured = FormattableString.Invariant($"sort right={sortRight:F1}px, content right={contentRight:F1}px");
                    return Math.Abs(sortRight - contentRight) <= 1 ? "pass" : measured;
                });
                Console.WriteLine($"PASS {_journey}: {measured}");
            }
            finally
            {
                CaptureAppList(list, dashboard.Current.BoundingRectangle, area,
                    Path.Combine(output, $"app-list-range-sort-{width}.png"));
            }
        }
    }

    private void CaptureAppList(AutomationElement list, System.Windows.Rect viewport, Rectangle area, string path)
    {
        var visible = System.Windows.Rect.Intersect(list.Current.BoundingRectangle, viewport);
        if (GetForegroundWindow() != _window || visible.IsEmpty)
            throw new InvalidOperationException("could not capture the visible Screeny app list");
        var crop = new Rectangle((int)Math.Ceiling(visible.X), (int)Math.Ceiling(visible.Y),
            (int)Math.Floor(visible.Width) - 1, (int)Math.Floor(visible.Height) - 1);
        if (!area.Contains(crop))
            throw new InvalidOperationException("could not capture the visible Screeny app list");
        using var image = new Bitmap(crop.Width, crop.Height);
        using var graphics = Graphics.FromImage(image);
        graphics.CopyFromScreen(crop.Location, Point.Empty, crop.Size);
        image.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    private void SelectPreset(string label)
    {
        Invoke(Id("DatePickerButton"), "date picker");
        AutomationElement? item = null;
        WaitFor("preset button", label, () =>
        {
            item = NamedButton(label);
            return Visible(item) && Visible(Calendar()) ? Text(item) : "picker not open";
        });
        Invoke(item, label);
        WaitFor("picker state", "closed", () => Visible(Calendar()) ? "open" : "closed");
    }

    private void CheckPresetFirstDay(Report range, Report first, string action, bool keyboard, string? output = null)
    {
        _journey = $"ARN-125 {range.Label} {(keyboard ? "Space" : "pointer")} then {action}";
        SelectPreset(range.Label);
        CheckDashboard(range, range.Label);
        Invoke(Id("DatePickerButton"), "date picker");

        var culture = CultureInfo.GetCultureInfo("en-US");
        var date = DateOnly.ParseExact(first.Start, "yyyy-MM-dd", culture);
        WaitFor("displayed start month", date.ToString("MMMM yyyy", culture), () =>
            Text(Id("HeaderButton")).Replace("\u200e", "").Replace("\u200f", ""));

        AutomationElement? cell = null;
        AutomationElement[] cells = [];
        double[] columns = [];
        WaitFor("first day cell", first.Start, () =>
        {
            var calendar = Calendar();
            if (!Visible(calendar)) return "picker not open";
            cells = calendar!.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ClassNameProperty, "CalendarViewDayItem"))
                .Cast<AutomationElement>().Where(Visible).ToArray();
            columns = cells.Select(c => c.Current.BoundingRectangle.X).Distinct().Order().ToArray();
            if (columns.Length != 7) return $"{columns.Length} weekday columns";
            var x = columns[((int)date.DayOfWeek + 6) % 7];
            var matches = cells.Where(c => Text(c) == date.Day.ToString(culture) && c.Current.BoundingRectangle.X == x)
                .OrderBy(c => c.Current.BoundingRectangle.Y).ToArray();
            cell = date.Day <= 15 ? matches.FirstOrDefault() : matches.LastOrDefault();
            return Visible(cell) && cell!.Current.IsEnabled ? first.Start : "no enabled day in its weekday column";
        });

        if (output is not null)
        {
            var end = DateOnly.ParseExact(range.End, "yyyy-MM-dd", culture);
            var rows = cells.Select(c => c.Current.BoundingRectangle.Y).Distinct().Order().ToArray();
            int Position(AutomationElement day)
            {
                var bounds = day.Current.BoundingRectangle;
                return Array.IndexOf(rows, bounds.Y) * 7 + Array.IndexOf(columns, bounds.X);
            }
            var firstPosition = Position(cell!);
            var days = cells.OrderBy(Position)
                .Select(day => (Cell: day, Date: date.AddDays(Position(day) - firstPosition))).ToArray();
            var expectedDates = days.Where(day => day.Date >= date && day.Date <= end).Select(day => day.Date);
            var selected = days.Where(day => IsSelected(day.Cell)).Select(day => day.Date);
            string Dates(IEnumerable<DateOnly> dates) => string.Join(", ", dates.Select(day => day.ToString("yyyy-MM-dd", culture)));
            if (range.Label == "Last 7 days") CapturePicker(output);
            if (Dates(selected) != Dates(expectedDates))
                throw new InvalidOperationException($"native calendar selection: expected [{Dates(expectedDates)}], found [{Dates(selected)}]");
            Console.WriteLine($"PASS {range.Label} visible native selection: {Dates(selected)}");

            if (range.Label == "Last 7 days" && date.Month == end.Month)
            {
                var tomorrow = days.Single(day => day.Date == end.AddDays(1));
                Click(tomorrow.Cell, expectEnabled: false);
                var retained = $"{range.Label} | {Dates(expectedDates)}";
                WaitFor("future day cannot change the draft", retained, () =>
                    $"{Text(Id("DatePickerCaption"))} | {Dates(days.Where(day => IsSelected(day.Cell)).Select(day => day.Date))}");
                Console.WriteLine($"PASS {tomorrow.Date:yyyy-MM-dd} cannot change the {range.Label} draft");
            }
        }

        if (keyboard)
        {
            cell!.SetFocus();
            WaitFor("native focus on first day", "True", () =>
                (AutomationElement.FocusedElement is { } focus && Automation.Compare(cell, focus)).ToString());
            Key(0x20);
            for (var i = 0; i < 24 && !ActionFocused(); i++) Key(0x09);
            WaitFor("native focus on " + action, "True", () => ActionFocused().ToString());
            Key(0x0D);
        }
        else
        {
            Click(cell);
            if (action == "Cancel")
            {
                WaitFor("first day selected before Cancel", "True", () => IsSelected(cell!).ToString());
            }
            Click(NamedButton(action));
        }

        WaitFor("picker state", "closed", () => Visible(Calendar()) ? "open" : "closed");
        var expected = action == "Cancel" ? CheckDashboard(range, range.Label) : CheckDashboard(first, FormatDate(first));
        Console.WriteLine($"PASS {_journey}: {expected}");
        if (action == "Done" && !keyboard)
        {
            _journey = "ARN-233 reopen the picked day";
            Invoke(Id("DatePickerButton"), "date picker");
            WaitFor("calendar caption with year", FormatDate(first), () => Text(Id("DatePickerCaption")));
            Invoke(NamedButton("Cancel"), "Cancel");
            WaitFor("picker state", "closed", () => Visible(Calendar()) ? "open" : "closed");
            Console.WriteLine($"PASS {_journey}: {FormatDate(first)}");
        }

        bool ActionFocused() => NamedButton(action) is { } button && AutomationElement.FocusedElement is { } focus
            && Automation.Compare(button, focus);
    }

    private static bool IsSelected(AutomationElement day) =>
        day.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern) &&
        ((SelectionItemPattern)pattern).Current.IsSelected;

    private void CapturePicker(string output)
    {
        var result = DwmGetWindowAttribute(_window, 9, out var frame, Marshal.SizeOf<WindowFrame>());
        var bounds = Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom);
        if (result != 0 || bounds.IsEmpty || !Screen.PrimaryScreen!.WorkingArea.Contains(bounds) ||
            GetForegroundWindow() != _window)
            throw new InvalidOperationException("Expected the entire foreground Screeny window to be visible for capture.");

        using var bitmap = new Bitmap(bounds.Width, bounds.Height);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
        bitmap.Save(Path.Combine(output, "last-7-days-picker.png"), System.Drawing.Imaging.ImageFormat.Png);
    }

    private string CheckDashboard(Report report, string label)
    {
        var title = report.Ranked ? "Screen Time Summary" : "Daily Screen Time Summary";
        var total = FormatDuration(report.Seconds);
        var expected = $"{label} | {FormatDate(report)} | {title} | chart={total} | summary={total}";
        WaitFor("dashboard versus SQLite", expected, () =>
            $"{Text(Id("DatePickerButton"))} | {Text(Id("DateDisplay"))} | {Text(Id("SummaryTitle"))} | " +
            $"chart={Text(Id("ChartTimeValue"))} | summary={Text(Id("TotalScreenTime"))}", 15000);
        return expected;
    }

    private static Report[] ReadLedger(string fixture, string db)
    {
        using var python = Process.Start(new ProcessStartInfo("python")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            ArgumentList = { "-I", "-B", fixture, "reports", db }
        })!;
        var reading = python.StandardOutput.ReadToEndAsync();
        if (!python.WaitForExit(10000))
        {
            python.Kill();
            throw new InvalidOperationException("SQLite oracle: expected report totals within 10 seconds, found a timeout");
        }
        if (python.ExitCode != 0)
            throw new InvalidOperationException($"SQLite oracle: expected successful read, found exit {python.ExitCode}");
        return JsonSerializer.Deserialize<Report[]>(reading.GetAwaiter().GetResult())!;
    }

    private string ReadRows()
    {
        var list = Id("UsageListView");
        if (list?.GetCurrentPattern(ItemContainerPattern.Pattern) is not ItemContainerPattern container)
            return "no list";
        var names = new List<string>();
        AutomationElement? item = null;
        while ((item = container.FindItemByProperty(item, null, null)) is not null)
        {
            if (item.TryGetCurrentPattern(VirtualizedItemPattern.Pattern, out var pattern))
                ((VirtualizedItemPattern)pattern).Realize();
            var name = item.Current.Name;
            if (string.IsNullOrEmpty(name))
                name = string.Join(", ", item.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
                    .Cast<AutomationElement>().Select(t => t.Current.Name));
            names.Add(name);
        }
        return string.Join(" | ", names);
    }

    private AutomationElement? Find(Condition condition) =>
        AutomationElement.FromHandle(_window).FindFirst(TreeScope.Descendants, condition);
    private AutomationElement? Id(string id) => Find(new PropertyCondition(AutomationElement.AutomationIdProperty, id));
    private AutomationElement? Calendar() => Find(new PropertyCondition(AutomationElement.ClassNameProperty, "CalendarView"));
    private AutomationElement? NamedButton(string label) => Find(new AndCondition(
        new PropertyCondition(AutomationElement.NameProperty, label),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
        new NotCondition(new PropertyCondition(AutomationElement.AutomationIdProperty, "DatePickerButton"))));
    private static string Text(AutomationElement? element) => element?.Current.Name ?? "absent";
    private bool Visible(AutomationElement? element) => element is not null && element.Current.ProcessId == app.Id &&
        !element.Current.IsOffscreen && element.Current.BoundingRectangle is { Width: > 0, Height: > 0 };

    private void Invoke(AutomationElement? element, string control)
    {
        if (!Visible(element) || !element!.Current.IsEnabled ||
            !element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
            throw new InvalidOperationException($"expected enabled, invokable {control}, found {Text(element)} without an enabled invoke target");
        ((InvokePattern)pattern).Invoke();
    }

    private void Click(AutomationElement? element, bool expectEnabled = true)
    {
        if (!Visible(element) || element!.Current.IsEnabled != expectEnabled || GetForegroundWindow() != _window)
            throw new InvalidOperationException($"expected a visible {(expectEnabled ? "enabled" : "disabled")} {Text(element)} in foreground Screeny");
        var bounds = element.Current.BoundingRectangle;
        var point = new Point((int)(bounds.Left + bounds.Width / 2), (int)(bounds.Top + bounds.Height / 2));
        GetWindowThreadProcessId(WindowFromPoint(point), out var owner);
        if (owner != app.Id || !SetCursorPos(point.X, point.Y))
            throw new InvalidOperationException($"pointer did not hit a Screeny-owned element at {point}");
        mouse_event(2, 0, 0, 0, 0);
        mouse_event(4, 0, 0, 0, 0);
        Thread.Sleep(200);
    }

    private void Key(byte key)
    {
        if (GetForegroundWindow() != _window)
            throw new InvalidOperationException("keyboard input not sent outside Screeny");
        keybd_event(key, 0, 0, 0);
        keybd_event(key, 0, 2, 0);
        Thread.Sleep(200);
    }

    private static void WaitFor(string field, string expected, Func<string> observe, int milliseconds = 8000)
    {
        var timer = Stopwatch.StartNew();
        var found = "no observation";
        do
        {
            try
            {
                found = observe();
                if (found == expected) return;
            }
            catch (ElementNotAvailableException ex) { found = ex.GetType().Name; }
            catch (COMException ex) { found = ex.GetType().Name; }
            Thread.Sleep(120);
        } while (timer.ElapsedMilliseconds < milliseconds);
        throw new InvalidOperationException($"{field}: expected [{expected}], found [{found}] after {milliseconds} ms");
    }

    private static string FormatDate(Report report)
    {
        var culture = CultureInfo.GetCultureInfo("en-US");
        var start = DateOnly.ParseExact(report.Start, "yyyy-MM-dd", culture);
        var end = DateOnly.ParseExact(report.End, "yyyy-MM-dd", culture);
        var last = end.ToString("MMM d, yyyy", culture);
        if (start == end) return last;
        return start.ToString(start.Year == end.Year ? "MMM d" : "MMM d, yyyy", culture) + " – " + last;
    }

    private static string FormatDuration(int seconds)
    {
        var time = TimeSpan.FromSeconds(seconds);
        if (time.Days > 0) return $"{time.Days}d {time.Hours}h {time.Minutes}m";
        if (time.Hours > 0) return $"{time.Hours}h {time.Minutes}m {time.Seconds}s";
        return time.Minutes > 0 ? $"{time.Minutes}m {time.Seconds}s" : $"{time.Seconds}s";
    }

    private sealed record Report(string Label, string Start, string End, bool Ranked, int Seconds, int IdleSeconds,
        int AverageSeconds, AppTotal MostUsed, AppTotal[] Apps);
    private sealed record AppTotal(string Name, int Seconds);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowFrame { public int Left, Top, Right, Bottom; }

    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out WindowFrame frame, int size);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out WindowFrame frame);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, nuint extra);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);
}
