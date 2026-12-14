using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Tests;

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
[DoNotParallelize]
public sealed class DashboardAndFormattingPropertyTests
{
    private static readonly string[] ActiveProcesses =
    [
        "Code", "code (x64)", "CODE (x86)", "msedge", "MsEdge", "IdleWorkshop", "iDLeRPG",
        "IdleClicker", "WindowsTerminal", "firefox", "  notepad++ (x64) ", "Obsidian"
    ];

    private static readonly string[] IdleVariants =
    [
        "Idle / Away", "idle / away", "IDLE / AWAY", "iDlE / aWaY"
    ];

    private static readonly string[] IgnoredProcesses =
    [
        "", "dwm", "svchost", "explorer", "MsMpEng", "Microsoft Windows Search",
        "Windows Input Experience", "My Shell Experience Host",
        System.Diagnostics.Process.GetCurrentProcess().ProcessName
    ];

    private sealed record SyntheticVisit(
        string ProcessName,
        int DayOffset,
        int StartSecondOfDay,
        int DurationMs,
        int Id,
        bool HasEndTime,
        bool IsFocused);

    private sealed record DashboardCase(
        DateTime RangeStart,
        int RangeDays,
        int NowOffsetDays,
        SyntheticVisit[] Visits)
    {
        public override string ToString() =>
            $"Range=[{RangeStart:yyyy-MM-dd} +{RangeDays - 1}d], NowOffset={NowOffsetDays}d, Visits={Visits.Length}";
    }

    [TestMethod]
    public void DashboardUsage_ExcludesAwayAndIgnored_ConservesTotalUnderSplitting_AndComputesDailyAverage()
    {
        PropertyCheck.ForAll(
            generate: rng =>
            {
                var start = new DateTime(2026, 1, 1).AddDays(rng.NextInt(0, 360));
                int rangeDays = rng.EdgeOrRange(1, 30, [1, 2, 7, 14, 30], 0.5);
                int nowOffset = rng.EdgeOrRange(0, rangeDays + 2, [0, rangeDays - 1, rangeDays], 0.5);
                int count = rng.NextInt(0, 24);
                var visits = new SyntheticVisit[count];
                for (int i = 0; i < count; i++)
                {
                    int kind = rng.NextInt(0, 9);
                    string proc = kind switch
                    {
                        <= 5 => rng.Pick(ActiveProcesses),
                        <= 7 => rng.Pick(IdleVariants),
                        _ => rng.Pick(IgnoredProcesses),
                    };
                    int dayOffset = rng.EdgeOrRange(-2, rangeDays + 2, [-1, 0, rangeDays - 1, rangeDays], 0.4);
                    int startSec = rng.NextInt(0, 70_000);
                    int durationMs = rng.EdgeOrRange(0, 14_400_000, [0, 1, 999, 4999, 5000, 9999, 10_000, 60_000, 3_600_000], 0.45);
                    int id = rng.NextBool(0.8) ? i + 1 : 0;
                    bool hasEnd = rng.NextBool(0.85);
                    bool focused = rng.NextBool(0.15);
                    visits[i] = new SyntheticVisit(proc, dayOffset, startSec, durationMs, id, hasEnd, focused);
                }
                return new DashboardCase(start, rangeDays, nowOffset, visits);
            },
            shrink: c => ShrinkDashboardCase(c),
            property: testCase =>
            {
                var end = testCase.RangeStart.AddDays(testCase.RangeDays - 1);
                var now = testCase.RangeStart.AddDays(testCase.NowOffsetDays).AddHours(23).AddMinutes(59);
                var records = testCase.Visits.Select(v => ToRecord(testCase.RangeStart, v)).ToList();

                var report = DashboardUsage.Calculate(records, testCase.RangeStart, end, now);
                var activeOnlyReport = DashboardUsage.Calculate(
                    records.Where(r => !r.IsIdle), testCase.RangeStart, end, now);

                // Away visits must never affect active Total, DailyAverage, or ActiveVisits ranking.
                Assert.AreEqual(activeOnlyReport.Total, report.Total,
                    "Idle / Away visits must never change active Usage Time.");
                Assert.AreEqual(activeOnlyReport.DailyAverage, report.DailyAverage,
                    "Idle / Away visits must never change Daily Average.");
                Assert.IsTrue(report.ActiveVisits.All(v => !v.IsIdle),
                    "ActiveVisits must exclude every Idle / Away record.");
                Assert.IsTrue(report.Visits.All(v => DashboardUsage.GetReportableProcessName(v.ProcessName) != null),
                    "Ignored system processes must never appear in DashboardUsage.Visits.");

                // Lookalike process names starting with "Idle" must count as active, never as Idle / Away.
                foreach (var lookalike in report.Visits.Where(v =>
                    v.ProcessName.StartsWith("Idle", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(v.ProcessName, AppUsageRecord.IdleProcessName, StringComparison.OrdinalIgnoreCase)))
                {
                    Assert.IsFalse(lookalike.IsIdle, $"Process '{lookalike.ProcessName}' must not be classified as Idle / Away.");
                }

                // Exact Total, DailyAverage, and IdleTotal formulas.
                long maxTotalTicks = testCase.RangeDays * TimeSpan.TicksPerDay;
                long expectedActiveTicks = Math.Min(report.ActiveVisits.Sum(v => v.Duration.Ticks), maxTotalTicks);
                int activeDayCount = report.ActiveVisits.Select(v => (v.Date == default ? v.StartTime : v.Date).Date).Distinct().Count();
                long expectedIdleTicks = report.Visits.Where(v => v.IsIdle).Sum(v => v.Duration.Ticks);

                Assert.AreEqual(TimeSpan.FromTicks(expectedActiveTicks), report.Total);
                Assert.AreEqual(TimeSpan.FromTicks(expectedActiveTicks / Math.Max(1, activeDayCount)), report.DailyAverage);
                Assert.AreEqual(TimeSpan.FromTicks(expectedIdleTicks), report.IdleTotal);

                // Split-invariance (PR #40): splitting eligible active visits into <5s fragments across apps on the same day
                // must preserve Total and DailyAverage identically.
                var fragmented = new List<AppUsageRecord>();
                foreach (var v in report.ActiveVisits)
                {
                    if (v.Duration >= TimeSpan.FromSeconds(6) && v.Duration <= TimeSpan.FromSeconds(60))
                    {
                        var remaining = v.Duration;
                        var cursor = v.StartTime;
                        int part = 0;
                        while (remaining > TimeSpan.Zero)
                        {
                            var chunk = remaining > TimeSpan.FromSeconds(2) ? TimeSpan.FromSeconds(2) : remaining;
                            fragmented.Add(new AppUsageRecord
                            {
                                Id = 1,
                                ProcessName = part % 2 == 0 ? "SplitAlpha" : "SplitBeta",
                                Date = v.Date,
                                StartTime = cursor,
                                EndTime = cursor + chunk,
                                _accumulatedDuration = chunk,
                            });
                            cursor += chunk;
                            remaining -= chunk;
                            part++;
                        }
                    }
                    else
                    {
                        fragmented.Add(v);
                    }
                }

                var fragmentedReport = DashboardUsage.Calculate(fragmented, testCase.RangeStart, end, now);
                Assert.AreEqual(report.Total, fragmentedReport.Total,
                    "Splitting visits into sub-5-second chunks across apps must not change Usage Time.");
                Assert.AreEqual(report.DailyAverage, fragmentedReport.DailyAverage,
                    "Splitting visits into sub-5-second chunks on the same days must not change Daily Average.");
            },
            trials: 250);
    }

    private sealed record SkewedLiveCase(
        int TodayHour,
        int TodayMinute,
        int SkewKind,
        int SkewMs,
        int LiveDurationMs,
        bool LiveIsIdle,
        int SavedCount,
        int[] SavedDurationsMs);

    [TestMethod]
    public void DashboardUsage_BoundarySkewAndBackwardClockStepLiveVisits_PreserveParityAndRejectInvalidRows()
    {
        PropertyCheck.ForAll(
            generate: rng =>
            {
                int savedCount = rng.NextInt(0, 6);
                var savedDurs = new int[savedCount];
                for (int i = 0; i < savedCount; i++)
                    savedDurs[i] = rng.EdgeOrRange(1000, 600_000, [1000, 4999, 5000, 10_000, 60_000], 0.4);
                return new SkewedLiveCase(
                    TodayHour: rng.EdgeOrRange(1, 22, [1, 10, 12, 22], 0.4),
                    TodayMinute: rng.NextInt(0, 59),
                    SkewKind: rng.NextInt(0, 2), // 0 = normal, 1 = <=1s NTP clamp, 2 = backward clock step
                    SkewMs: rng.EdgeOrRange(1, 14_400_000, [1, 200, 999, 1000, 120_000, 3_600_000], 0.5),
                    LiveDurationMs: rng.EdgeOrRange(5000, 600_000, [5000, 12_000, 60_000, 300_000], 0.5),
                    LiveIsIdle: rng.NextBool(0.25),
                    SavedCount: savedCount,
                    SavedDurationsMs: savedDurs);
            },
            property: c =>
            {
                var today = new DateTime(2026, 6, 15);
                var now = today.AddHours(c.TodayHour).AddMinutes(c.TodayMinute);
                var records = new List<AppUsageRecord>();
                long expectedActiveTicks = 0;
                long expectedIdleTicks = 0;

                for (int i = 0; i < c.SavedCount; i++)
                {
                    var dur = TimeSpan.FromMilliseconds(c.SavedDurationsMs[i]);
                    var s = today.AddHours(1).AddMinutes(i * 15);
                    records.Add(new AppUsageRecord
                    {
                        Id = i + 1,
                        ProcessName = "SavedApp",
                        ApplicationName = "SavedApp",
                        Date = today,
                        StartTime = s,
                        EndTime = s + dur,
                        _accumulatedDuration = dur
                    });
                    expectedActiveTicks += dur.Ticks;
                }

                var liveDur = TimeSpan.FromMilliseconds(c.LiveDurationMs);
                DateTime liveStart = c.SkewKind switch
                {
                    0 => now - liveDur,
                    1 => now - liveDur + TimeSpan.FromMilliseconds(Math.Min(1000, c.SkewMs)),
                    _ => now + TimeSpan.FromMilliseconds(Math.Min(c.SkewMs, (int)Math.Max(1000, (today.AddDays(1) - now - liveDur - TimeSpan.FromSeconds(1)).TotalMilliseconds)))
                };
                if (liveStart < today) liveStart = today;

                var liveRecord = new AppUsageRecord
                {
                    Id = 0,
                    ProcessName = c.LiveIsIdle ? AppUsageRecord.IdleProcessName : "LiveApp",
                    ApplicationName = c.LiveIsIdle ? AppUsageRecord.IdleProcessName : "LiveApp",
                    Date = today,
                    StartTime = liveStart,
                    EndTime = liveStart + liveDur,
                    IsFocused = !c.LiveIsIdle,
                    _accumulatedDuration = liveDur
                };
                records.Add(liveRecord);
                if (c.LiveIsIdle) expectedIdleTicks += liveDur.Ticks;
                else expectedActiveTicks += liveDur.Ticks;

                // Add invalid records that must never be counted.
                records.Add(new AppUsageRecord
                {
                    Id = 0, ProcessName = "FutureDay", Date = today.AddDays(1),
                    StartTime = today.AddDays(1).AddHours(1), EndTime = today.AddDays(1).AddHours(2),
                    _accumulatedDuration = TimeSpan.FromHours(1)
                });
                records.Add(new AppUsageRecord
                {
                    Id = 0, ProcessName = "NullEnd", Date = today,
                    StartTime = today.AddHours(2), EndTime = null, IsFocused = true,
                    _accumulatedDuration = TimeSpan.FromMinutes(10)
                });
                records.Add(new AppUsageRecord
                {
                    Id = 999, ProcessName = "StoredFocused", Date = today,
                    StartTime = today.AddHours(3), EndTime = today.AddHours(4), IsFocused = true,
                    _accumulatedDuration = TimeSpan.FromHours(1)
                });
                records.Add(new AppUsageRecord
                {
                    Id = 0, ProcessName = "Inverted", Date = today,
                    StartTime = today.AddHours(5), EndTime = today.AddHours(4),
                    _accumulatedDuration = TimeSpan.FromHours(1)
                });

                var report = DashboardUsage.Calculate(records, today, today.AddDays(2), now);
                Assert.IsTrue(report.Visits.Contains(liveRecord), "Valid live visit on Today must never be dropped.");
                Assert.AreEqual(TimeSpan.FromTicks(expectedActiveTicks), report.Total);
                Assert.AreEqual(TimeSpan.FromTicks(expectedIdleTicks), report.IdleTotal);
                Assert.HasCount(c.SavedCount + 1, report.Visits);

                var listed = DashboardUsage.ListedApps(report.Visits).ToList();
                Assert.IsTrue(listed.Any(x => x.ProcessName == liveRecord.ProcessName && x.Duration == liveDur));
            },
            trials: 250);
    }

    [TestMethod]
    public void RankAppsAndListedApps_GroupBeforeThresholdAndSortDeterministically()
    {
        PropertyCheck.ForAll(
            generate: rng =>
            {
                int count = rng.NextInt(0, 20);
                var visits = new (string Process, int Ms, bool HasHandle)[count];
                for (int i = 0; i < count; i++)
                {
                    string proc = rng.Pick(ActiveProcesses);
                    int ms = rng.EdgeOrRange(1, 20_000, [1, 1000, 2000, 2500, 3000, 4999, 5000, 5001, 10_000], 0.5);
                    visits[i] = (proc, ms, rng.NextBool(0.3));
                }
                return visits;
            },
            shrink: items => PropertyShrink.Array(items, minLength: 0),
            property: items =>
            {
                var day = new DateTime(2026, 5, 20, 9, 0, 0);
                var records = items.Select((item, idx) => new AppUsageRecord
                {
                    Id = idx + 1,
                    ProcessName = item.Process,
                    WindowHandle = item.HasHandle ? (IntPtr)(idx + 1) : IntPtr.Zero,
                    Date = day.Date,
                    StartTime = day.AddSeconds(idx),
                    EndTime = day.AddSeconds(idx).AddMilliseconds(item.Ms),
                    _accumulatedDuration = TimeSpan.FromMilliseconds(item.Ms),
                }).ToList();

                var ranked = DashboardUsage.RankApps(records).ToList();
                var listed = DashboardUsage.ListedApps(records).ToList();

                // Conservation of total duration across RankApps.
                Assert.AreEqual(
                    records.Sum(r => r.Duration.Ticks),
                    ranked.Sum(r => r.Duration.Ticks),
                    "RankApps must conserve total duration across all visits.");

                // Unique normalized case-insensitive keys & deterministic ordering.
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < ranked.Count; i++)
                {
                    Assert.IsTrue(seen.Add(ranked[i].ProcessName), "RankApps emitted duplicate process group.");
                    if (i > 0)
                    {
                        bool validOrder = ranked[i - 1].Duration > ranked[i].Duration ||
                            (ranked[i - 1].Duration == ranked[i].Duration &&
                             StringComparer.OrdinalIgnoreCase.Compare(ranked[i - 1].ProcessName, ranked[i].ProcessName) <= 0);
                        Assert.IsTrue(validOrder, "RankApps ordering violated Duration desc, ProcessName asc.");
                    }
                }

                // ListedApps filters ONLY AFTER grouping (>= 5s), so multiple short visits summing to >=5s stay listed.
                var expectedListed = ranked.Where(r => r.Duration >= DashboardUsage.ShortestListedVisit).ToList();
                CollectionAssert.AreEqual(
                    expectedListed.Select(x => (x.ProcessName, x.Duration)).ToArray(),
                    listed.Select(x => (x.ProcessName, x.Duration)).ToArray());

                // IsShortIgnoredRow obeys the exact 10-second cutoff for ignored processes.
                foreach (var ignored in IgnoredProcesses)
                {
                    var under = new AppUsageRecord { ProcessName = ignored, _accumulatedDuration = TimeSpan.FromMilliseconds(9999) };
                    var atCutoff = new AppUsageRecord { ProcessName = ignored, _accumulatedDuration = TimeSpan.FromSeconds(10) };
                    Assert.IsTrue(DashboardUsage.IsShortIgnoredRow(under), $"Ignored '{ignored}' at 9.999s must be short-ignored.");
                    Assert.IsFalse(DashboardUsage.IsShortIgnoredRow(atCutoff), $"Ignored '{ignored}' at 10s must not be short-ignored.");
                }
            },
            trials: 250);
    }

    private sealed record SliceSpec(string Process, string AppName, string Title, long DurationMs, bool NonPositiveEnd, string CultureName);

    [TestMethod]
    public void UsageSliceTryCreate_EnforcesBoundsAndInvariantGregorianDateKeyAcrossCultures()
    {
        var cultures = new[] { "en-US", "th-TH", "ar-SA", "fa-IR", "ja-JP", "he-IL" };
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            PropertyCheck.ForAll(
                generate: rng => new SliceSpec(
                    Process: rng.Pick<string>(["", "   ", "editor", "  Code  ", "Idle / Away"]),
                    AppName: rng.Pick<string>(["", "  ", "My App", "  Editor  "]),
                    Title: rng.Pick<string>(["", " Doc ", "Window"]),
                    DurationMs: rng.EdgeOrRange(-1000, 120_000_000, [-1000, 0, 1, 500, 86_400_000, 86_400_001, 100_000_000], 0.5),
                    NonPositiveEnd: rng.NextBool(0.15),
                    CultureName: rng.Pick(cultures)),
                property: spec =>
                {
                    var culture = new CultureInfo(spec.CultureName, useUserOverride: false);
                    if (spec.CultureName == "ja-JP") culture.DateTimeFormat.Calendar = new JapaneseCalendar();
                    CultureInfo.CurrentCulture = culture;

                    var start = new DateTimeOffset(2024, 2, 29, 14, 30, 0, TimeSpan.FromHours(-5));
                    var duration = TimeSpan.FromMilliseconds(spec.DurationMs);
                    var end = spec.NonPositiveEnd ? start.AddSeconds(-1) : start + TimeSpan.FromMilliseconds(Math.Max(1, spec.DurationMs));

                    bool created = UsageSlice.TryCreate(spec.Process, spec.AppName, spec.Title, start, end, duration, out var slice);
                    bool shouldCreate = !string.IsNullOrWhiteSpace(spec.Process) && end > start && duration > TimeSpan.Zero;

                    Assert.AreEqual(shouldCreate, created);
                    if (!created)
                    {
                        Assert.IsNull(slice);
                        return;
                    }

                    Assert.IsNotNull(slice);
                    Assert.AreEqual(spec.Process.Trim(), slice.ProcessName);
                    Assert.AreEqual(string.IsNullOrWhiteSpace(spec.AppName) ? spec.Process.Trim() : spec.AppName.Trim(), slice.ApplicationName);
                    Assert.AreEqual(spec.Title.Trim(), slice.WindowTitle);
                    Assert.AreEqual(duration > UsageSlice.MaximumDuration ? UsageSlice.MaximumDuration : duration, slice.Duration);
                    Assert.AreEqual("2024-02-29", slice.StorageKey.Date,
                        $"StorageKey.Date must always be invariant Gregorian yyyy-MM-dd under {spec.CultureName}.");
                },
                trials: 200);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    private sealed record MetadataSpec(
        string ProcessName,
        string? ModulePath,
        DriveType DriveType,
        string? ProductName,
        string? FileDescription,
        bool ThrowOnPathRead);

    [TestMethod]
    public void ApplicationProcessingAndIconIdentity_OnlyProbeLocalDrivesAndNormalizeConsistently()
    {
        var paths = new string?[]
        {
            null, "", @"\\server\share\app.exe", @"relative\app.exe", @"C:nodir.exe",
            @"C:\Program Files\App\app.exe", @"D:\Tools\tool.exe", @"E:\Portable\run.exe", @"/usr/bin/app"
        };
        var drives = Enum.GetValues<DriveType>();
        var products = new string?[]
        {
            null, "", "   ", "Microsoft® Windows® Operating System", "Visual Studio Code", "Notepad"
        };
        var descriptions = new string?[] { null, "", "   ", "Windows Notepad", "Host Process" };

        PropertyCheck.ForAll(
            generate: rng => new MetadataSpec(
                ProcessName: rng.Pick(ActiveProcesses),
                ModulePath: rng.Pick(paths),
                DriveType: rng.Pick(drives),
                ProductName: rng.Pick(products),
                FileDescription: rng.Pick(descriptions),
                ThrowOnPathRead: rng.NextBool(0.15)),
            property: spec =>
            {
                var record = new AppUsageRecord { ProcessId = 42, ProcessName = spec.ProcessName };
                bool versionReadCalled = false;

                ApplicationProcessingHelper.ProcessApplicationRecord(
                    record,
                    getModulePath: _ => spec.ThrowOnPathRead ? throw new Win32Exception("Access denied") : spec.ModulePath,
                    readVersionNames: _ =>
                    {
                        versionReadCalled = true;
                        return (spec.ProductName, spec.FileDescription);
                    },
                    readDriveType: _ => spec.DriveType);

                bool hasWindowsDriveRoot = spec.ModulePath is { Length: >= 3 } p && p[1] == ':' && p[2] == '\\';
                bool isLocalDrive = spec.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram;
                bool shouldProbe = !spec.ThrowOnPathRead && hasWindowsDriveRoot && isLocalDrive;

                Assert.AreEqual(shouldProbe, versionReadCalled,
                    $"Version metadata read violated local-drive privacy guard for path='{spec.ModulePath}', drive={spec.DriveType}.");

                var expectedProcess = ApplicationNameNormalizer.NormalizeProcessName(spec.ProcessName);
                Assert.AreEqual(expectedProcess, record.ProcessName);
                Assert.IsFalse(string.IsNullOrWhiteSpace(record.ApplicationName));
                Assert.AreNotEqual("Microsoft® Windows® Operating System", record.DisplayName,
                    "Generic Windows product name must never surface as DisplayName.");

                // AppIconIdentity cache key must be normalized, trimmed, case-insensitive, and idempotent.
                var key1 = AppIconIdentity.CreateProcessCacheKey(record);
                var key2 = AppIconIdentity.CreateProcessCacheKey(new AppUsageRecord { ProcessName = $"  {expectedProcess.ToUpperInvariant()} (x86) " });
                Assert.AreEqual(expectedProcess.ToLowerInvariant(), key1);
                Assert.AreEqual(key1, key2);
            },
            trials: 200);
    }

    [TestMethod]
    public void TimeFormatter_PreservesSummaryDayCapAndRowTotalHoursContracts()
    {
        var summaryRegex = new Regex(@"^(?:\d+d \d+h \d+m|\d+h \d+m \d+s|\d+m \d+s|\d+s)$");
        var rowRegex = new Regex(@"^(?:\d+h \d+m \d+s|\d+m \d+s|\d+s)$");

        PropertyCheck.ForAll(
            generate: rng => TimeSpan.FromMilliseconds(rng.EdgeOrRange(
                0, 400L * 86_400_000L,
                [0, 500, 1000, 59_000, 60_000, 3_599_000, 3_600_000, 86_399_000, 86_400_000, 365L * 86_400_000L, 366L * 86_400_000L],
                0.5)),
            property: span =>
            {
                string summary = TimeFormatter.FormatTimeSpan(span, useTotalHours: false);
                string row = TimeFormatter.FormatTimeSpan(span, useTotalHours: true);

                Assert.IsTrue(summaryRegex.IsMatch(summary), $"Invalid summary format '{summary}' for {span}.");
                Assert.IsTrue(rowRegex.IsMatch(row), $"Invalid row format '{row}' for {span}.");

                if (span.TotalDays > 365)
                {
                    Assert.AreEqual("365d 0h 0m", summary, "Summary format must cap durations above 365 days.");
                }
                else if (span.TotalDays >= 1)
                {
                    Assert.AreEqual($"{(int)span.TotalDays}d {span.Hours}h {span.Minutes}m", summary);
                }
                else
                {
                    Assert.AreEqual(row, summary, "Sub-day durations must format identically in summary and row modes.");
                }

                if (span.TotalHours >= 1)
                    Assert.AreEqual($"{(int)span.TotalHours}h {span.Minutes}m {span.Seconds}s", row);
                else if (span.TotalMinutes >= 1)
                    Assert.AreEqual($"{span.Minutes}m {span.Seconds}s", row);
                else
                    Assert.AreEqual($"{span.Seconds}s", row);

                var record = new AppUsageRecord { ProcessName = "editor", ApplicationName = "Editor", _accumulatedDuration = span };
                Assert.AreEqual($"Editor, {record.FormattedDuration}", record.ToString());
            },
            trials: 200);
    }

    private sealed record PeriodSpec(string Locale, DateTime Start, int SpanDays, bool ExplicitSameEnd);

    [TestMethod]
    public void DatePickerPopupFormatPeriod_ShowsBothYearsIfAndOnlyIfDisplayCalendarYearOrEraDiffers()
    {
        var locales = new[] { "en-US", "ar-SA", "th-TH", "ja-JP", "he-IL", "fa-IR" };
        // Edge dates include Hijri New Year (2024-07-07), Gregorian New Year (2024-12-31), Reiwa era start (2019-05-01), leap day (2024-02-29).
        var anchorStarts = new[]
        {
            new DateTime(2019, 4, 28),
            new DateTime(2024, 2, 27),
            new DateTime(2024, 7, 4),
            new DateTime(2024, 12, 28),
            new DateTime(2025, 3, 19),
            new DateTime(2025, 9, 20),
        };
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            PropertyCheck.ForAll(
                generate: rng =>
                {
                    var locale = rng.Pick(locales);
                    var start = rng.NextBool(0.5)
                        ? rng.Pick(anchorStarts).AddDays(rng.NextInt(0, 5))
                        : new DateTime(2018, 1, 1).AddDays(rng.NextInt(0, 3200));
                    int span = rng.EdgeOrRange(0, 400, [0, 1, 6, 7, 14, 30, 365], 0.5);
                    return new PeriodSpec(locale, start, span, rng.NextBool());
                },
                property: spec =>
                {
                    var culture = new CultureInfo(spec.Locale, useUserOverride: false);
                    if (spec.Locale == "ja-JP") culture.DateTimeFormat.Calendar = new JapaneseCalendar();
                    CultureInfo.CurrentCulture = culture;

                    DateTime? end = spec.SpanDays == 0 ? (spec.ExplicitSameEnd ? spec.Start : null) : spec.Start.AddDays(spec.SpanDays);
                    string actual = DatePickerPopup.FormatPeriod(spec.Start, end);

                    if (spec.SpanDays == 0)
                    {
                        Assert.AreEqual(spec.Start.ToString("MMM d, yyyy", culture), actual);
                        Assert.IsFalse(actual.Contains(" – ", StringComparison.Ordinal));
                        return;
                    }

                    var last = end!.Value;
                    var calendar = culture.DateTimeFormat.Calendar;
                    bool sameYearAndEra = calendar.GetYear(spec.Start) == calendar.GetYear(last) &&
                                          calendar.GetEra(spec.Start) == calendar.GetEra(last);

                    string expectedFirst = spec.Start.ToString(sameYearAndEra ? "MMM d" : "MMM d, yyyy", culture);
                    string expectedLast = last.ToString("MMM d, yyyy", culture);
                    Assert.AreEqual($"{expectedFirst} – {expectedLast}", actual,
                        $"Display-calendar year/era rule failed for {spec.Locale} {spec.Start:yyyy-MM-dd}..{last:yyyy-MM-dd}.");
                },
                trials: 250);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [TestMethod]
    public void StartupLaunchPolicy_HidesWindowOnlyOnSubsequentWindowsStartupLaunches()
    {
        foreach (bool fromStartup in new[] { false, true })
        {
            foreach (bool isFirstRun in new[] { false, true })
            {
                bool expected = !fromStartup || isFirstRun;
                Assert.AreEqual(expected, StartupLaunchPolicy.ShouldShowWindow(fromStartup, isFirstRun));
            }
        }
    }

    private static AppUsageRecord ToRecord(DateTime rangeStart, SyntheticVisit v)
    {
        var day = rangeStart.AddDays(v.DayOffset);
        var start = day.AddSeconds(v.StartSecondOfDay);
        var duration = TimeSpan.FromMilliseconds(v.DurationMs);
        return new AppUsageRecord
        {
            Id = v.Id,
            ProcessName = v.ProcessName,
            ApplicationName = v.ProcessName,
            Date = day,
            StartTime = start,
            EndTime = v.HasEndTime ? start + duration : null,
            IsFocused = v.IsFocused,
            _accumulatedDuration = duration,
        };
    }

    private static IEnumerable<DashboardCase> ShrinkDashboardCase(DashboardCase c)
    {
        foreach (var visits in PropertyShrink.Array(c.Visits, minLength: 0))
            yield return c with { Visits = visits };
    }
}
