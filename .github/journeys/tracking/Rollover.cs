using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using System.Windows.Automation;

internal static partial class Probe
{
    private static bool IsRollover(string[] args) => args is [_, _, _, _, _, _, "rollover-day" or "rollover-range"];

    private static void ObserveRollover(string[] args, Process owner, nint target, nint screeny)
    {
        var range = args[^1] == "rollover-range";
        var day = range ? "Feb 23 – Feb 29, 2024" : "Feb 29, 2024";
        var display = range ? day : "Yesterday";
        var midnight = new DateTimeOffset(2024, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var observationFrom = DateTimeOffset.UtcNow;

        if (range) SelectPreset("Last 7 days");
        string Text(string id) => Id(screeny, id)?.Current.Name ?? "absent";
        Wait(() => Text("DateDisplay") == day && Text("TotalScreenTime") == "0s", "initialLeapReport", 8000);

        var started = Switch(target, owner);
        Hold(target, owner, 22000);
        Click(target, owner, Center(Bounds(target)));
        var input = ReadInput();
        var last = input.At.AddMilliseconds(-input.Age);
        Need(input.Age < 1500 && (midnight - last).TotalSeconds is >= 20 and <= 160, "lastInputOnLeapDay");
        Console.WriteLine($"ROLLOVER selection={day} lastInput={last:O}");

        _stage = "rolloverBeforeDetection";
        WaitIdle(target, owner, input, 280000, 294000);
        Need(Ledger([]) == "OK []", "nothingFinalizedBeforeIdleDetection");
        Need(Text("DatePickerButton") == display && Text("TotalScreenTime") == "0s", "selectionRetainedAcrossMidnight");

        _stage = "rolloverCommittedSlices";
        WaitIdle(target, owner, input, 310000, 324000);
        var visits = new Visit[] {
            new(A, started, new(last.AddSeconds(-1), last.AddSeconds(1))),
            new(Idle, new(last.AddSeconds(-1), last.AddSeconds(1)), new(midnight, midnight))
        };
        string? ledger = null;
        Wait(() => (ledger = Ledger(visits)).StartsWith("OK ", StringComparison.Ordinal), "rolloverLedgerNotCommitted", 8000);
        var durations = JsonSerializer.Deserialize<int[]>(ledger![3..])!;
        Need(durations is [>= 20, >= 20], "meaningfulCommittedDurations");
        Console.WriteLine($"ROLLOVER committedActive={durations[0]}s committedIdle={durations[1]}s");
        var unchanged = MatchesReport();
        Need(Foreground(target, owner) && input.Tick == ReadInput().Tick, "observationDidNotReturnInput");

        SelectPreset("Yesterday");
        day = "Feb 29, 2024";
        display = "Yesterday";
        Need(MatchesReport(), "reselectionDidNotReadCommittedHistory");
        Need(Ledger(visits) == ledger, "reportReadChangedOwnedLedger");
        Need(unchanged, "pinnedReportDidNotRefresh");

        string Ledger(Visit[] expected)
        {
            var line = ReadLedger(args, JsonSerializer.Serialize(new { visits = expected, observationFrom, screenyFrom = (string?)null, rollover = true }));
            if (line.StartsWith("FAIL ", StringComparison.Ordinal)) throw new Stop(line);
            return line;
        }

        bool MatchesReport()
        {
            string observed = "";
            try
            {
                Wait(() =>
                {
                    var chart = Text("ChartTimeValue");
                    var total = Text("TotalScreenTime");
                    var idle = Text("IdleTimeValue");
                    var rank = Text("MostUsedApp");
                    var rankTime = Text("MostUsedAppTime");
                    var selected = Text("DateDisplay");
                    var picker = Text("DatePickerButton");
                    observed = $"{selected}|{picker}|chart={chart}|usage={total}|idle={idle}|most={rank}|mostTime={rankTime}";
                    return selected == day && picker == display && chart == total &&
                        (total == Format(durations[0]) || total == Format(durations[0] + 1)) &&
                        idle == Format(durations[1]) && rank == "Screeny Tracking Fixture" && rankTime == Format(durations[0]);
                }, "reportDidNotMatchLedger", 16000);
                Console.WriteLine($"ROLLOVER report={observed}");
                return true;
            }
            catch (Stop)
            {
                Console.WriteLine($"ROLLOVER staleReport={observed}");
                return false;
            }
        }

        void SelectPreset(string name)
        {
            ((InvokePattern)Id(screeny, "DatePickerButton")!.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            AutomationElement? option = null;
            Wait(() => (option = AutomationElement.FromHandle(screeny).FindFirst(TreeScope.Descendants,
                new AndCondition(new PropertyCondition(AutomationElement.NameProperty, name),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)))) is
                    { Current.IsOffscreen: false }, "visiblePreset:" + name, 8000);
            ((InvokePattern)option!.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        }

        static string Format(int seconds) => seconds >= 60 ? $"{seconds / 60}m {seconds % 60}s" : $"{seconds}s";
    }
}
