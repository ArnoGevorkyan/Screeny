# How Screeny tracks and displays usage

## Startup and tracking

[Program.cs](../Program.cs) recognizes startup from the packaged Windows startup task or an exact, case-insensitive `--startup`, `/startup`, or `-startup` argument. It uses the same decision whether or not another instance is running. [App.xaml.cs](../App.xaml.cs) initializes SQLite and shows the window on manual launches and on first run. A later startup launch can leave the window hidden, but [MainWindow.xaml.cs](../MainWindow.xaml.cs) still starts tracking, registers the notification area icon, and combines the user's tracking choice with temporary pause reasons such as sleep and display off.

If a known interactive launch fails before `App` takes over, Screeny attempts a redacted local diagnostic and shows a Windows dialog with retry instructions. Startup tasks and explicit startup switches do not show this dialog. Relaunch requests wait for the owner's UI thread to accept activation; if the owner is exiting, a manual relaunch retries until it can claim the lease or times out with the launch dialog. A failed request to reopen a running Screeny never starts another tracker.

[WindowTrackingService](../Services/WindowTrackingService.cs) observes the foreground window and owns the open usage record. It publishes snapshots for live display. When an interval ends, the tracker raises `UsageSliceFinalized` with a [UsageSlice](../Models/UsageSlice.cs).

A failed input-age read does not change idle state. The tracker resolves the process name from the observed window owner and discards the capture if that owner changes during the read. If the capture fails after idle ends, the tracker retries on the next poll that observes recent input or media playback. The visit starts when a capture succeeds; the gap stays untracked.

Playing media holds off idle only when Windows reports it for the foreground app. Before the idle threshold, the tracker waits for five seconds without input and checks for playback at most once every five seconds. When idle starts or the display turns off, the cutoff cannot go back past the last poll that confirmed playback for that visit, even if the last input was earlier. The tracker matches the session's app ID to the foreground window or process. For desktop apps without an app ID, it accepts the executable path or the executable name that older media sessions report. If Windows doesn't provide a match, normal idle detection applies. Windows reports media ownership at the app level, so Screeny can't distinguish tabs within a browser or detect calls that Windows doesn't report as playing.

The tracker measures elapsed time with a monotonic clock. It refreshes the Windows time zone before reading wall time. It projects the end of each visit from its start and elapsed time, using the zone captured at the start. A manual clock adjustment does not change an open visit's stamps or duration. A time zone change ends the current visit in its original zone and starts the next one in the new zone. If a new visit would start up to one second before the previous visit ended in the same zone, the tracker uses the previous end as the boundary. After a larger rollback, the next visit uses the corrected wall time. Its timestamps can overlap earlier history even though tracking counts each elapsed interval once.

A visit that reaches midnight on its projected timeline is split at the first instant of the new day in the capture zone. An open foreground visit can wait for input past midnight before saving that split, so a later idle decision does not need to rewrite saved time. Endpoints keep their local UTC offsets, including across daylight saving changes, and each slice uses its local start date for the ledger day. Screeny does not recalculate older saved durations.

## Local history

[MainWindow.UI.cs](../MainWindow.UI.cs) sends finalized slices to [UsageSliceWriter](../Services/UsageSliceWriter.cs). The writer queues slices in memory, retries a busy database, and retries read-only or unopenable database errors up to eight times before it reports unsaved usage. The writer's health drives the **Saving delayed** and **Some usage not saved** status text. Slices still queued when the process ends are lost. Open records are never written as history. **Delete all data…** pauses the writer and deletes on a background thread, so the window keeps responding while another program holds the database's write lock. If the lock outlasts the 30-second SQLite command timeout, the deletion fails, deletes nothing, and keeps the queued slices.

On a confirmed Windows end-session notification, Screeny stops tracking and gives the existing writer up to three seconds to save before returning. A canceled notification leaves tracking running. Screeny does not veto sign-out if storage is still unavailable.

[DatabaseService](../Services/DatabaseService.cs) owns the SQLite schema, migrations, and history queries. After initialization, it opens the database without creating a replacement and, when Windows provides a file ID, checks that it reopened the same file. FAT32 and exFAT volumes have no file ID, so there it reopens the same path without the check. Each row holds the process name, application name, interval times, and duration in milliseconds. New durations can include a fractional millisecond; old whole-millisecond values are unchanged. Window titles are not stored.

Screeny checks existing ledgers for corruption at startup. Periodic maintenance uses SQLite's `PRAGMA optimize` to refresh query planner statistics when needed.

Storage keys and report lookups use the Gregorian recording day regardless of the Windows calendar. Screeny does not rewrite older day keys. A visit previously saved under a different calendar key may still not appear on its recording day.

The database path in code is `%LOCALAPPDATA%\ScreenTimeTracker\screentime.db`. Windows can redirect that path for packaged installs.

## Dashboard

[MainWindow.xaml](../MainWindow.xaml) defines the dashboard. [MainViewModel.cs](../MainViewModel.cs) holds the selected dates, tracking status, and displayed app lists. The [date picker](../Helpers/DatePickerPopup.cs) supplies a day or a preset range, and [ChartHelper](../Helpers/ChartHelper.cs) draws the charts. The window sets the date button and summary captions from the committed selection, not from a history read.

Reports merge three sources at read time: SQLite rows, finalized slices still in the writer queue, and the open record. A row already in SQLite wins over its queued or open copy. The merge uses the same date, process, start, and end key as the writer. Reports never save usage.

A slice finalized for a prior day refreshes the visible report if its stored date is in the selection. The read includes queued and saved slices; an open visit still contributes only when the selection includes today.

The live row uses elapsed time through the tracker's last observation. For a saved or queued visit longer than 16 hours, the report uses its recorded duration, up to 24 hours, if it fits the span of its endpoints. The check uses the stored offsets when present. If the endpoints don't establish that span, the 16-hour limit still applies. This changes the report, not the ledger.

The hourly chart uses saved offsets to split visits at local hour and offset changes. The two occurrences of a repeated hour have separate bars when the second has usage. Rows without offsets keep their wall-clock placement, and the headline still uses stored durations.

WinUI resolves the date picker brushes in light and dark. In contrast mode the popup applies the system Window and WindowText colors together, because its separate visual tree can retain the normal background. The window leaves `AppWindow.TitleBar.PreferredTheme` at `Legacy` so Windows App SDK's background theme listener never races title bar repaints, and updates both the caption button palette and the chart's existing Skia label paints on the UI thread when theme or contrast changes.

The app list skips stored rows without an end time and never rewrites them. A row with an end time counts its stored duration, even when an older version saved it with `is_focused = 1`. It groups by process name, which is also the icon key, and shows the saved application name. Rows with no saved name, or with the generic `Microsoft® Windows® Operating System` product name, show the process name. The daily list applies the five-second minimum to each app's combined total; an open visit contributes once it reaches five seconds on its own. Today's scheduled refresh updates the daily list and chart from one read.

The Idle subtotal matches the tracker's full `Idle / Away` process marker, ignoring case. Those visits stay in the history and app list but do not count toward Usage Time, the chart, Daily Average, or Most Used. Daily Average divides active usage by the number of days with active usage.

The range list groups visits by process and orders them by duration using the streaming report engine. Switching to individual visits loads those rows on demand, with the chart from the same read, and reuses them on later toggles within the same selection. Range rows and live overlay rows follow the daily list's rules in `DashboardUsage`: visits shorter than `ShortestListedVisit` (5 s), Screeny's own process, and filtered system processes are left out. A ranked app shows once its total reaches 5 s.

Every dashboard read goes through one queue in `MainWindow.RefreshReport`, which runs one read at a time. A request that arrives during a read discards that read's result and reads again. `ReportRefreshPlan` decides whether a read reloads the list rows.

Hiding or minimizing the window pauses dashboard reads and redraws, but not tracking or history writes. Showing the window again reloads the selected dates once, unless a read error is waiting for the user to retry. While visible, the dashboard timer can update relative date labels at midnight without reading history or running periodic tracking work when paused.

See the [repository guidelines](../AGENTS.md#reliability-rules) before you change tracking, storage, or aggregation.
