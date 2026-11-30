# How Screeny tracks and displays usage

## Startup and tracking

[App.xaml.cs](../App.xaml.cs) initializes SQLite and creates the window. Windows startup can leave the window hidden, but [MainWindow.xaml.cs](../MainWindow.xaml.cs) still initializes tracking and the notification area icon. [MainWindow.Logic.cs](../MainWindow.Logic.cs) combines the user's tracking choice with temporary pause reasons such as sleep and display off.

[WindowTrackingService](../Services/WindowTrackingService.cs) observes the foreground window and owns the open usage record. It publishes snapshots for live display. When an interval ends, the tracker emits a `UsageSliceFinalized` event with a [UsageSlice](../Models/UsageSlice.cs).

## Local history

[MainWindow.UI.cs](../MainWindow.UI.cs) sends finalized slices to [UsageSliceWriter](../Services/UsageSliceWriter.cs). The writer queues slices in memory and retries a busy database. When SQLite reports read-only or cannot open the ledger, the writer keeps the oldest pending slice for up to eight delayed retries, then reports unsaved usage if recovery fails. Closing the process can lose pending slices. Open records are never written as history.

[DatabaseService](../Services/DatabaseService.cs) owns the SQLite schema, migrations, and history queries. After initialization, it opens the database without creating a replacement and checks the opened file against the original Windows file ID when available. FAT32 and exFAT volumes don't provide one, so there Screeny reopens the same path without that check. Each saved row holds the process name, application name, interval times, and duration. The tracker reads the foreground window title, but the SQLite insert doesn't store it.

The database path in code is `%LOCALAPPDATA%\ScreenTimeTracker\screentime.db`. Windows can redirect that path for packaged installs. Usage history stays on the device.

## Dashboard

[MainWindow.xaml](../MainWindow.xaml) defines the dashboard. [MainViewModel.cs](../MainViewModel.cs) holds the selected dates, tracking status, and commands. The [date picker](../Helpers/DatePickerPopup.cs) supplies a selected day or preset range. The window updates the summaries and charts with [ChartHelper](../Helpers/ChartHelper.cs). Reports capture eligible open usage and finalized visits waiting to be saved before reading SQLite. A finalized visit already in the SQLite snapshot takes precedence over its queued or open copy, using the same date, process, start, and end key as the writer. Reports do not save usage. For a selected range, the list, chart, and summary use the required visit read without a separate grouped read.

For the app list, the daily query skips unfinished stored rows before grouping by process. The range view skips them when it builds the list from raw visits. Neither path deletes or rewrites these rows, and live records still use the existing overlay. A stored row with an end time is a finished visit, even when an older version saved it with `is_focused = 1`: the lists, chart and headline count its stored duration, and the flag is left as stored. The list and Most Used keep the process name as each app's identity and icon key, and show the saved application name. New rows save the executable's product name, or its file description when the product name is empty or is the generic `Microsoft® Windows® Operating System`. Rows saved without a name, or with the generic product name `Microsoft® Windows® Operating System` that older versions saved for inbox tools such as Notepad, show the process name. Stored names are not rewritten. Each list row's accessible name is its display name and duration, from `AppUsageRecord.ToString`, so Narrator doesn't read the class name.

Hiding or minimizing the window suspends dashboard reads, redraws, and icon retries, not foreground tracking or queued history writes. Showing it again reloads the selected period once, even when tracking is paused, unless a read error is waiting for an explicit retry. A failed refresh keeps the last report for those dates. Short finalized visits count in the headline totals and active-day average even when the daily list filters out an app row.

If the writer reports a terminal refusal for a visit that contributed to the selected day's or date range's list, the presenter checks that exact visit in the next report read. If the visit is missing, it updates the list and chart from that read. A successful save during active tracking leaves the normal refresh schedule and the list intact, even if an earlier loss still marks history as incomplete.

An explicit history selection shows loading and read errors in the dashboard, without opening a dialog or changing dates. A successful erase invalidates pending selection work before publishing the empty dashboard. Cancel and failed erases do not invalidate the selection.

See the [repository guidelines](../AGENTS.md#reliability-rules) before changing tracking, storage, or aggregation.
