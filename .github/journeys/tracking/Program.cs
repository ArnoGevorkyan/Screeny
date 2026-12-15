using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using Windows.Media;
using Windows.Media.Control;
using Windows.Media.Playback;
using Forms = System.Windows.Forms;

internal static partial class Probe
{
    private const string A = "TrackerSmokeA", B = "TrackerSmokeB", Idle = "Idle / Away";
    private const string FixtureLabel = "Screeny Tracking Fixture";
    private const string MediaTitle = "Screeny journey synthetic background playback";
    private static string _stage = "preflight";

    private sealed record Moment(DateTimeOffset Min, DateTimeOffset Max);
    private sealed record Visit(string Name, Moment Start, Moment End);
    private sealed record InputStamp(uint Tick, uint Age, DateTimeOffset At);
    private sealed class Stop(string predicate) : Exception(predicate);
    private sealed class TargetForm : Forms.Form
    {
        protected override bool ShowWithoutActivation => true;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--target"] or ["--playing-target"])
        {
            using var player = args[0] == "--playing-target" ? new MediaPlayer() : null;
            if (player != null)
            {
                player.CommandManager.IsEnabled = false;
                var controls = player.SystemMediaTransportControls;
                controls.IsEnabled = true;
                controls.IsPlayEnabled = true;
                controls.IsPauseEnabled = true;
                var display = controls.DisplayUpdater;
                display.Type = MediaPlaybackType.Music;
                display.MusicProperties.Title = MediaTitle;
                display.Update();
                controls.PlaybackStatus = MediaPlaybackStatus.Playing;
            }
            using var target = new TargetForm { Text = "Screeny synthetic foreground", TopMost = true };
            Forms.Application.Run(target);
            return 0;
        }

        var owned = new List<Process>();
        var result = 1;
        try
        {
            Need(args.Length is 6 or 7 or 9, "arguments");
            if (IsRollover(args))
                Need(TimeZoneInfo.Local.Id == "UTC" && DateTime.Today == new DateTime(2024, 2, 29), "leapDayClock");
            else
                Need(DateTime.Now.TimeOfDay < TimeSpan.FromHours(24) - TimeSpan.FromMinutes(9), "localDayBoundary");
            SetProcessDpiAwarenessContext(new nint(-4));
            Need(SetThreadExecutionState(0x80000003) != 0, "keepDesktopAwake");
            Observe(args, owned);
            result = 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"STOP phase={_stage} expected=success found={(ex is Stop ? ex.Message : ex.ToString())}");
        }
        finally
        {
            foreach (var p in owned.AsEnumerable().Reverse())
            {
                try
                {
                    if (!p.HasExited)
                    {
                        p.Kill();
                        Need(p.WaitForExit(5000), "ownedExit");
                    }
                }
                catch
                {
                    Console.WriteLine("STOP phase=cleanup expected=owned-process-exited found=cleanup-failure");
                    result = 1;
                }
                finally { p.Dispose(); }
            }
            SetThreadExecutionState(0x80000000);
        }
        if (result == 0 && args.Length == 6) Console.WriteLine("RESULT nativeTrackerSmoke=pass");
        return result;
    }

    private static void Observe(string[] args, List<Process> owned)
    {
        var screen = Forms.Screen.PrimaryScreen!.WorkingArea;
        Need(screen.Width >= 940 && screen.Height >= 650, "desktopGeometry");
        bool trackingJourney = args.Length == 6;
        _stage = trackingJourney ? "manualLaunchWithStartupLikeArgument" : "manualLaunch";
        if (trackingJourney)
        {
            string marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Screeny", ".firstrun");
            Need(File.Exists(marker), "establishedProfileAfterClockJourneys");
        }
        var app = Start(args[0], owned, trackingJourney ? "note=--startup-archive" : null);
        var screeny = Window(app);
        if (trackingJourney)
            Need(AreDpiAwarenessContextsEqual(GetWindowDpiAwarenessContext(screeny), new nint(-4)), "screenyPerMonitorV2");
        var appRect = Bounds(screeny);
        Place(screeny, screen.Left + 8, screen.Top + 8, Math.Min(appRect.Width, screen.Width - 16),
            Math.Min(appRect.Height, screen.Height - 16));
        var neutral = new Point(Bounds(screeny).Left + 350, Bounds(screeny).Top + 45);
        Click(screeny, app, neutral);
        Wait(() => Status(screeny) == "Active", "activeScreeny", 20000);
        var trackingToggle = (InvokePattern)Id(screeny, "TrackingStatusButton")!.GetCurrentPattern(InvokePattern.Pattern);
        trackingToggle.Invoke();
        Wait(() => Status(screeny) == "Paused", "pauseBeforeFixtureSetup", 8000);
        if (args.Length == 9)
            SelectIndividualVisits(screeny);

        var a = Start(args[1], owned, "--target");
        var b = Start(args[2], owned, args.Length == 6 ? "--playing-target" : "--target");
        Need(a.ProcessName == A && b.ProcessName == B, "fixtureProcessNames");
        var aw = Window(a);
        var bw = Window(b);
        Place(aw, screen.Left + 40, screen.Top + 240, 290, 180);
        Place(bw, screen.Left + 380, screen.Top + 240, 290, 180);
        Click(screeny, app, neutral);
        Need(SetWindowPos(aw, 0, 0, 0, 0, 0, 0x0013) && SetWindowPos(bw, 0, 0, 0, 0, 0, 0x0013),
            "raiseOwnedTargetsWithoutActivation");
        Need(Foreground(screeny, app), "fixtureOrderKeptScreenyForeground");
        trackingToggle.Invoke();
        Wait(() => Status(screeny) == "Active", "resumeAfterFixtureSetup", 8000);

        Hold(screeny, app, 2500);
        Need(ReadInput().Age < 10000, "recentInputBeforeMeasurement");
        if (IsRollover(args))
        {
            ObserveRollover(args, a, aw, screeny);
            return;
        }
        if (args.Length == 7)
        {
            ObserveTimeZoneChange(args, a, aw, b, bw, app, screeny, neutral);
            return;
        }
        if (args.Length == 9)
        {
            ObserveClockStep(args, a, aw, b, bw, app, screeny, neutral);
            return;
        }

        string? ledger = null;
        bool ReadShortVisit(int count)
        {
            ledger = ReadLedger(args, JsonSerializer.Serialize(new { shortReturn = count }));
            if (ledger.StartsWith("FAIL ", StringComparison.Ordinal)) throw new Stop(ledger);
            return ledger.StartsWith("SHORT ", StringComparison.Ordinal);
        }

        var today = DateTime.Today;
        var day = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var expectedDate = today.ToString("MMM d, yyyy", CultureInfo.CurrentCulture);
        _stage = "shortReturnSetup";
        Wait(() => ReadShortVisit(0), "cleanTargetLedgerBeforeShortReturn", 8000);
        _stage = "returnToShortVisit";
        Switch(aw, a);
        Hold(aw, a, 3700);
        Switch(screeny, app, neutral);
        Wait(() => ReadShortVisit(1), "shortVisitCommitted", 8000);

        Switch(aw, a);
        Hold(aw, a, 6200);
        Wait(() => Foreground(aw, a) && Id(screeny, "TotalScreenTime")?.Current.Name is { } total &&
            total != "0s" && total != ledger!.Split()[1] && ReadDailyRow(screeny).Duration == total,
            "dailyListAndHeadlineWhileLive", 14000);
        Switch(screeny, app, neutral);
        trackingToggle.Invoke();
        var comparison = "WAIT";
        try
        {
            Wait(() =>
            {
                var (name, row) = ReadDailyRow(screeny);
                var dashboard = new
                {
                    day, expectedDate, date = Id(screeny, "DateDisplay")?.Current.Name,
                    selection = Id(screeny, "DatePickerButton")?.Current.Name, status = Status(screeny),
                    fixtureRow = name == FixtureLabel, row, headline = Id(screeny, "TotalScreenTime")?.Current.Name
                };
                var observed = ReadLedger(args, JsonSerializer.Serialize(new { shortReturn = 2, dashboard }));
                if (observed.StartsWith("FAIL ", StringComparison.Ordinal)) throw new Stop(observed);
                if (observed == "WAIT") return false;
                comparison = observed;
                return comparison.StartsWith("MATCH ", StringComparison.Ordinal);
            }, "pausedDailyDashboardMatchesLedger", 9000);
        }
        catch (Stop ex) when (ex.Message.StartsWith("pausedDailyDashboardMatchesLedger", StringComparison.Ordinal))
        {
            throw new Stop($"{ex.Message}; {comparison}");
        }
        Console.WriteLine($"PASS daily short visit plus return matches SQLite {comparison[6..]}");
        trackingToggle.Invoke();
        Wait(() => Status(screeny) == "Active", "resumeAfterShortReturn", 8000);

        var observationFrom = DateTimeOffset.UtcNow;
        var visits = new List<Visit>();
        DateTimeOffset? screenyFrom = null;
        string Ledger(string phase)
        {
            _stage = phase;
            var payload = JsonSerializer.Serialize(new { visits, screenyFrom, observationFrom });
            string? digest = null;
            Wait(() =>
            {
                var line = ReadLedger(args, payload);
                if (line == "WAIT") return false;
                if (line.StartsWith("FAIL ", StringComparison.Ordinal))
                    throw new Stop($"ledger expected=valid-finalized-rows found={line[5..]}");
                Need(line.Length == 67 && line.StartsWith("OK ", StringComparison.Ordinal) &&
                    line[3..].All(Uri.IsHexDigit), "ledgerProtocol");
                digest = line[3..];
                return true;
            }, "durableRowsNotObserved", 9000);
            Console.WriteLine($"LEDGER phase={phase} expectedVisits={visits.Count}");
            return digest!;
        }

        Ledger("measurementStart");
        _stage = "activeSwitches";
        var firstA = Switch(aw, a);
        Hold(aw, a, 6000);
        Ledger("firstAOpen");
        var firstB = Switch(bw, b);
        visits.Add(new(A, firstA, firstB));
        Ledger("firstAFinalized");
        Hold(bw, b, 6000);
        _stage = "backgroundMediaFixture";
        string? mediaSource = null;
        Wait(() => (mediaSource = FindPlayingFixture()) != null, "syntheticMediaNotPlaying", 12000);
        var longA = Switch(aw, a);
        Hold(aw, a, 6000);
        Click(aw, a, Center(Bounds(aw)));
        var lastInput = ReadInput();
        Need(lastInput.Age < 1500, "idleAnchor");
        visits.Add(new(B, firstB, longA));
        Ledger("firstBFinalized");

        _stage = "realIdle";
        var nearCutoff = WaitIdle(aw, a, lastInput, 290000, 300000);
        Ledger("activeBeforeCutoff");
        _stage = "realIdle";
        var afterCutoff = WaitIdle(aw, a, lastInput, 312000, 325000);
        Need(FindPlayingFixture() == mediaSource, "syntheticMediaStoppedBeforeIdle");
        Console.WriteLine("MEDIA samePlayingSession=true ownerWasBackground=true");
        Console.WriteLine($"IDLE beforeMs={nearCutoff.Age} afterMs={afterCutoff.Age} sameInputTick=true ownedForeground=true");
        var inputAt = afterCutoff.At.AddMilliseconds(-afterCutoff.Age);
        var idleStart = new Moment(inputAt.AddSeconds(-1), inputAt.AddSeconds(1));
        visits.Add(new(A, longA, idleStart));
        Ledger("idleOpen");
        Need(Foreground(aw, a) && ReadInput().Tick == lastInput.Tick, "inputBeforeReturn");

        _stage = "inputReturn";
        var returned = Click(aw, a, Center(Bounds(aw)));
        var newInput = ReadInput();
        Need(Foreground(aw, a) && newInput.Tick != lastInput.Tick && newInput.Age < 1500,
            "inputReturnSameForeground");
        Console.WriteLine($"INPUT returned=true sameForeground=true idleMs={newInput.Age}");
        visits.Add(new(Idle, idleStart, returned));
        Ledger("idleFinalized");
        Hold(aw, a, 7000);
        Ledger("returnedAOpen");

        _stage = "postIdleSwitches";
        var secondB = Switch(bw, b);
        visits.Add(new(A, returned, secondB));
        Ledger("returnedAFinalized");
        Hold(bw, b, 6000);
        Ledger("secondBOpen");

        _stage = "pause";
        var screenyActive = Switch(screeny, app, neutral);
        screenyFrom = screenyActive.Min;
        visits.Add(new(B, secondB, screenyActive));
        Ledger("secondBFinalized");
        Hold(screeny, app, 3500);
        Ledger("screenyOpen");
        _stage = "pause";
        var button = Id(screeny, "TrackingStatusButton");
        Need(button is not null && button.Current.ProcessId == app.Id && !button.Current.IsOffscreen &&
            button.Current.IsEnabled && button.Current.Name == "Active" &&
            button.Current.HelpText == "Pause tracking", "pauseControl");
        var bounds = button.Current.BoundingRectangle;
        Need(!bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0, "pauseBounds");
        var paused = Click(screeny, app, new Point((int)(bounds.X + bounds.Width / 2), (int)(bounds.Y + bounds.Height / 2)));
        Wait(() => Foreground(screeny, app) && Status(screeny) == "Paused" &&
            Id(screeny, "TrackingStatusButton")?.Current is { Name: "Paused", HelpText: "Resume tracking" },
            "pauseAcknowledged", 8000);
        visits.Add(new("Screeny", screenyActive, paused));
        var pauseSnapshot = Ledger("pauseFinalized");

        _stage = "pausedSwitches";
        Switch(aw, a);
        Hold(aw, a, 7500);
        Need(Ledger("pausedA") == pauseSnapshot, "pausedLedgerChanged");
        Switch(bw, b);
        Hold(bw, b, 7500);
        Need(Ledger("pausedB") == pauseSnapshot, "pausedLedgerChanged");
        Switch(screeny, app, neutral);
        Hold(screeny, app, 2000);
        Need(Ledger("pausedScreeny") == pauseSnapshot && Status(screeny) == "Paused", "pauseNotAuthoritative");
    }

    private static string? FindPlayingFixture()
    {
        var manager = GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask()
            .WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        foreach (var session in manager.GetSessions())
        {
            if (session.GetPlaybackInfo()?.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                continue;
            var properties = session.TryGetMediaPropertiesAsync().AsTask()
                .WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            if (properties?.Title == MediaTitle && session.SourceAppUserModelId is { Length: > 0 } source)
                return source;
        }
        return null;
    }

    private static void ObserveClockStep(string[] args, Process a, nint aw, Process b, nint bw,
        Process app, nint screeny, Point neutral)
    {
        _stage = "clockStep";
        Need(args[6] is "-2" or "2", "clockStepMustBeTwoMinutes");
        var first = Switch(aw, a);
        var elapsed = Stopwatch.StartNew();
        Hold(aw, a, 6200);
        var beforeRow = WaitForLiveRow(screeny, a);
        Need(Math.Abs(beforeRow - elapsed.Elapsed.TotalSeconds) < 2.5,
            $"beforeStepRow expected=about-{elapsed.Elapsed.TotalSeconds:F1}s found={beforeRow}s");

        var before = DateTimeOffset.UtcNow;
        var adjusting = Stopwatch.StartNew();
        var psi = new ProcessStartInfo(args[7]) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-File", args[8], "-AdjustMinutes", args[6] })
            psi.ArgumentList.Add(argument);
        using var clock = Process.Start(psi)!;
        if (!clock.WaitForExit(12000))
        {
            clock.Kill(true);
            clock.WaitForExit(5000);
            throw new Stop("clockAdjustmentTimeout");
        }
        Need(clock.ExitCode == 0, "clockAdjustmentFailed");
        var deltaSeconds = (DateTimeOffset.UtcNow - before - adjusting.Elapsed).TotalSeconds;
        var wantedSeconds = args[6] == "-2" ? -120 : 120;
        Need(Math.Abs(deltaSeconds - wantedSeconds) < 3, $"clockStep expected={wantedSeconds}s found={deltaSeconds:F3}s");
        Hold(aw, a, 2700);
        var afterRow = WaitForLiveRow(screeny, a);
        Need(afterRow > beforeRow && Math.Abs(afterRow - elapsed.Elapsed.TotalSeconds) < 2.5,
            $"afterStepRow expected=advancing-and-about-{elapsed.Elapsed.TotalSeconds:F1}s found={afterRow}s before={beforeRow}s");
        Console.WriteLine($"PASS LiveRow stepSeconds={wantedSeconds} before={beforeRow}s after={afterRow}s elapsed={elapsed.Elapsed.TotalSeconds:F1}s");
        Console.WriteLine($"CLOCK stepSeconds={deltaSeconds:F3} sameForeground=true");

        var second = Switch(bw, b);
        var measuredMs = elapsed.ElapsedMilliseconds;
        Hold(bw, b, 4200);
        var last = Switch(screeny, app, neutral);
        var deadline = Stopwatch.StartNew();
        Wait(() =>
        {
            var line = ReadLedger(args, JsonSerializer.Serialize(new
            {
                clock = new { wantedSeconds, first, second, last, measuredMs, diagnose = deadline.ElapsedMilliseconds >= 9500 }
            }));
            if (line == "WAIT") return false;
            if (!line.StartsWith("PASS ", StringComparison.Ordinal)) throw new Stop(line);
            Console.WriteLine(line);
            return true;
        }, "clockLedgerTimeout", 12000);
        CheckRangeListModeToggle(screeny, a);
    }

    private static void SelectIndividualVisits(nint screeny)
    {
        _stage = "selectIndividualVisits";
        var window = AutomationElement.FromHandle(screeny);
        AutomationElement? Find(string name, ControlType type) => window.FindFirst(TreeScope.Descendants,
            new AndCondition(new PropertyCondition(AutomationElement.NameProperty, name),
                new PropertyCondition(AutomationElement.ControlTypeProperty, type)));
        ((InvokePattern)Id(screeny, "DatePickerButton")!.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        Wait(() =>
        {
            if (Find("Last 7 days", ControlType.Button) is not { Current.IsOffscreen: false } preset) return false;
            ((InvokePattern)preset.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            return true;
        }, "lastSevenDaysPreset", 5000);
        Wait(() => Id(screeny, "RangeListMode") is { Current.IsOffscreen: false }, "rangeListMode", 5000);
        SelectRangeListMode(screeny, "Individual visits");
    }

    private static void SelectRangeListMode(nint screeny, string name)
    {
        var window = AutomationElement.FromHandle(screeny);
        var mode = Id(screeny, "RangeListMode")!;
        var dropdown = (ExpandCollapsePattern)mode.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        dropdown.Expand();
        Wait(() =>
        {
            if (window.FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.NameProperty, name),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem)))
                is not { Current.IsOffscreen: false } option) return false;
            ((SelectionItemPattern)option.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            return true;
        }, $"rangeListOption:{name}", 5000);
        Wait(() => ((SelectionPattern)mode.GetCurrentPattern(SelectionPattern.Pattern)).Current.GetSelection()
            .SingleOrDefault()?.Current.Name == name, $"rangeListSelected:{name}", 5000);
        if (dropdown.Current.ExpandCollapseState == ExpandCollapseState.Expanded) dropdown.Collapse();
    }

    private static void CheckRangeListModeToggle(nint screeny, Process owner)
    {
        _stage = "rangeListModeToggle";
        int visit = 0, ranked = 0;
        Wait(() => TryReadRow(screeny, owner, out visit), "visitRowBeforeToggle", 5000);
        SelectRangeListMode(screeny, "Time by app");
        try
        {
            Wait(() => TryReadRow(screeny, owner, out ranked) && ranked == visit, "rankedRowMatchesVisit", 12000);
        }
        catch (Stop ex)
        {
            throw new Stop($"{ex.Message} visit={visit}s ranked={ranked}s");
        }
        SelectRangeListMode(screeny, "Individual visits");
        Wait(() => TryReadRow(screeny, owner, out int kept) && kept == visit, "visitRowKeptAfterToggle", 5000);
        Console.WriteLine($"PASS RangeListMode toggle visit={visit}s ranked={ranked}s");
    }

    private static int WaitForLiveRow(nint screeny, Process owner)
    {
        int seconds = 0;
        Wait(() => TryReadRow(screeny, owner, out seconds), "liveTargetRow", 5000);
        return seconds;
    }

    private static bool TryReadRow(nint screeny, Process owner, out int seconds)
    {
        seconds = 0;
        var processName = owner.ProcessName;
        var productName = FileVersionInfo.GetVersionInfo(owner.MainModule!.FileName).ProductName;
        if (Id(screeny, "UsageListView") is not { } list) return false;
        foreach (AutomationElement item in list.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem)))
        {
            var name = item.Current.Name;
            if (!name.StartsWith(processName + ",", StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrEmpty(productName) || !name.StartsWith(productName + ",", StringComparison.OrdinalIgnoreCase)))
                continue;
            var duration = Regex.Match(name, @",\s*(?:(\d+)h )?(?:(\d+)m )?(-?\d+)s\s*$");
            if (!duration.Success) continue;
            int Part(int index) => int.TryParse(duration.Groups[index].Value, out int part) ? part : 0;
            seconds = Part(1) * 3600 + Part(2) * 60 + Part(3);
            return true;
        }
        return false;
    }

    private static void ObserveTimeZoneChange(string[] args, Process a, nint aw, Process b, nint bw,
        Process app, nint screeny, Point neutral)
    {
        _stage = "timeZoneChange";
        Need(args[6] == "zone", "zoneMode");
        var oldOffset = DateTimeOffset.Now.Offset;
        var tokyo = TimeSpan.FromHours(9);
        var tokyoTime = DateTimeOffset.UtcNow.ToOffset(tokyo).TimeOfDay;
        var (zone, newOffset) = tokyoTime < TimeSpan.FromMinutes(5) || tokyoTime > TimeSpan.FromHours(24) - TimeSpan.FromMinutes(5)
            ? ("UTC", TimeSpan.Zero)
            : ("Tokyo Standard Time", tokyo);
        Need(oldOffset != newOffset, "distinctTimeZones");
        var first = Switch(aw, a);
        Hold(aw, a, 6200);
        var psi = new ProcessStartInfo("tzutil.exe") { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "/s", zone } };
        using var change = Process.Start(psi)!;
        Need(change.WaitForExit(10000) && change.ExitCode == 0, "timeZoneChangeApplied");
        TimeZoneInfo.ClearCachedData();
        Need(DateTimeOffset.Now.Offset == newOffset, "probeSeesNewZone");
        var second = Switch(bw, b);
        Hold(bw, b, 5200);
        var last = Switch(screeny, app, neutral);
        Wait(() =>
        {
            var line = ReadLedger(args, JsonSerializer.Serialize(new
            {
                zone = new { first, second, last, before = oldOffset.TotalMinutes, after = newOffset.TotalMinutes }
            }));
            if (line == "WAIT") return false;
            if (!line.StartsWith("PASS ", StringComparison.Ordinal)) throw new Stop(line);
            Console.WriteLine(line);
            return true;
        }, "zoneLedgerTimeout", 12000);
    }

    private static string ReadLedger(string[] args, string payload)
    {
        var psi = new ProcessStartInfo(args[3])
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "-I", "-B", args[4], "observe", args[5] })
            psi.ArgumentList.Add(argument);
        using var reader = Process.Start(psi)!;
        var stdout = reader.StandardOutput.ReadToEndAsync();
        var stderr = reader.StandardError.ReadToEndAsync();
        reader.StandardInput.Write(payload);
        reader.StandardInput.Close();
        if (!reader.WaitForExit(3000))
        {
            reader.Kill();
            throw new Stop("ledgerReaderTimeout");
        }
        var line = stdout.GetAwaiter().GetResult().Trim();
        _ = stderr.GetAwaiter().GetResult();
        Need(reader.ExitCode == 0, "ledgerReaderFailed");
        return line;
    }

    private static InputStamp WaitIdle(nint window, Process owner, InputStamp anchor, uint min, uint max)
    {
        InputStamp? stamp = null;
        Wait(() =>
        {
            Need(Foreground(window, owner), "idleForegroundLost");
            stamp = ReadInput();
            Need(stamp.Tick == anchor.Tick && stamp.Age <= max, "idleInterruptedOrLate");
            return stamp.Age >= min;
        }, "idleTimeout", (int)max + 1000);
        return stamp!;
    }

    private static InputStamp ReadInput()
    {
        var info = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        Need(GetLastInputInfo(ref info), "lastInputInfo");
        return new(info.Time, unchecked((uint)Environment.TickCount - info.Time), DateTimeOffset.UtcNow);
    }

    private static Moment Switch(nint window, Process owner, Point? point = null)
    {
        Need(!Foreground(window, owner), "mustProduceForegroundEdge");
        return Click(window, owner, point ?? Center(Bounds(window)));
    }

    private static Moment Click(nint window, Process owner, Point point)
    {
        Need(GetAncestor(WindowFromPoint(point), 2) == window && Owner(window) == owner.Id, "ownedHitTarget");
        Need(SetCursorPos(point.X, point.Y) && GetAncestor(WindowFromPoint(point), 2) == window, "positionOwnedPointer");
        var start = DateTimeOffset.UtcNow;
        Input[] events = [new() { Mouse = new() { Flags = 0x0002 } }, new() { Mouse = new() { Flags = 0x0004 } }];
        Need(SendInput(2, events, Marshal.SizeOf<Input>()) == 2, "sendPhysicalInput");
        Wait(() => Foreground(window, owner), "foregroundHitNotDelivered", 3500);
        return new(start, DateTimeOffset.UtcNow.AddSeconds(3));
    }

    private static void Hold(nint window, Process owner, int ms)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.ElapsedMilliseconds < ms)
        {
            Need(Foreground(window, owner), "holdForegroundLost");
            Thread.Sleep(100);
        }
        Need(Foreground(window, owner), "holdForegroundLost");
    }

    private static bool Foreground(nint window, Process owner) =>
        GetForegroundWindow() == window && Owner(window) == owner.Id;

    private static Process Start(string path, List<Process> owned, string? argument = null)
    {
        var fullPath = Path.GetFullPath(path);
        var psi = new ProcessStartInfo(fullPath)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(fullPath)!
        };
        if (argument is not null) psi.ArgumentList.Add(argument);
        var process = Process.Start(psi) ?? throw new Stop("launch");
        owned.Add(process);
        return process;
    }

    private static nint Window(Process process)
    {
        nint window = 0;
        Wait(() =>
        {
            process.Refresh();
            Need(!process.HasExited, "ownedProcessExited");
            window = process.MainWindowHandle;
            return window != 0 && Owner(window) == process.Id;
        }, "ownedWindow", 30000);
        return window;
    }

    private static AutomationElement? Id(nint window, string id) =>
        AutomationElement.FromHandle(window).FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, id));

    private static string? Status(nint window) => Id(window, "TrackingStatusText")?.Current.Name;

    private static (string? Name, string? Duration) ReadDailyRow(nint window)
    {
        if (Id(window, "UsageListView")?.GetCurrentPattern(ItemContainerPattern.Pattern) is not ItemContainerPattern list)
            return default;
        var row = list.FindItemByProperty(null, null, null);
        if (row == null || list.FindItemByProperty(row, null, null) != null) return default;
        if (row.TryGetCurrentPattern(VirtualizedItemPattern.Pattern, out var pattern))
            ((VirtualizedItemPattern)pattern).Realize();
        var fields = row.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
        if (fields.Count == 2) return (fields[0].Current.Name, fields[1].Current.Name);
        var label = row.Current.Name;
        var separator = label.LastIndexOf(", ", StringComparison.Ordinal);
        return separator >= 0 ? (label[..separator], label[(separator + 2)..]) : (null, label);
    }

    private static void Place(nint w, int x, int y, int width, int height) =>
        Need(SetWindowPos(w, 0, x, y, width, height, 0x0014), "placeOwnedWindow");

    private static Rectangle Bounds(nint w)
    {
        Need(GetWindowRect(w, out var r), "ownedBounds");
        return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    }

    private static Point Center(Rectangle r) => new(r.Left + r.Width / 2, r.Top + r.Height / 2);

    private static void Wait(Func<bool> test, string predicate, int ms)
    {
        var elapsed = Stopwatch.StartNew();
        do
        {
            try { if (test()) return; }
            catch (ElementNotAvailableException) { }
            catch (COMException) { }
            Thread.Sleep(100);
        } while (elapsed.ElapsedMilliseconds < ms);
        throw new Stop($"{predicate} expected=true found=false-or-timeout");
    }

    private static void Need([DoesNotReturnIf(false)] bool pass, string predicate)
    {
        if (!pass) throw new Stop($"{predicate} expected=true found=false");
    }

    private static uint Owner(nint w)
    {
        GetWindowThreadProcessId(w, out uint pid);
        return pid;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Time; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X, Y; public uint Data, Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Explicit)] private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public MouseInput Mouse;
    }

    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint flags);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern nint GetWindowDpiAwarenessContext(nint window);
    [DllImport("user32.dll")] private static extern bool AreDpiAwarenessContextsEqual(nint first, nint second);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint w, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint w, out Rect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint w, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint w, uint flags);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput info);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] inputs, int size);
}
