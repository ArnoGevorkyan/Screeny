# Privacy Policy for Screeny

*Last updated: November 29, 2026*

Screeny keeps your usage history and diagnostic logs on your device. It doesn't upload them, send telemetry, or offer cloud sync or backup.

## Usage history

While tracking is on, Screeny checks which app is in the foreground. For each period of use, it saves a record ID, the app's process name and display name, the date, start and end times, duration, whether the app had focus, and when the record was saved.

Screeny reads window titles and executable paths while it runs. It uses titles to split sessions and paths to find app names and icons. It looks up a display name in an executable only when its path starts with a drive letter that Windows identifies as local. It doesn't save titles, paths, process IDs, or window handles. A title change can start a new session, so the timing of that change can appear in your history.

Screeny saves history in an SQLite database named `screentime.db`. Screeny doesn't encrypt it. SQLite can create journal files beside it. If Screeny detects damage at startup, it leaves the database in place. These files are in `%LOCALAPPDATA%\ScreenTimeTracker`. For the Microsoft Store version, Windows can store them in a private app data folder instead.

## Diagnostic logs

Screeny writes `app_log.txt` in the same folder. Startup entries can include timestamps, how Screeny started, and Windows and .NET versions. Error entries include the event, the exception type, and an error code. Screeny doesn't let the log grow past 1 MiB.

Logs from older versions can contain launch arguments, computer and folder names, error messages, and stack traces. Screeny doesn't remove or clean old log entries. Older versions could also write `Screeny_ErrorLog.txt` next to the app.

Treat the database, its journal and backup files, and the logs as private. Don't attach them to a public support request.

## Delete your data

To delete your usage history, right-click the Screeny icon in the notification area and select **Delete all data…**. This deletes the records if Screeny can open the database. It doesn't delete the database file, the logs, backups, or the file that marks the first launch. It isn't a secure erase. If tracking is on, Screeny records new usage after the deletion.

When you uninstall Screeny, Windows removes the files it kept in the private app data folder. If `%LOCALAPPDATA%\ScreenTimeTracker` existed before Screeny first ran, the history database stays in that folder after uninstall. Logs and backups outside the private folder can also stay. To remove them, delete the folder. Read [how Windows handles app data for packaged desktop apps](https://learn.microsoft.com/en-us/windows/msix/desktop/desktop-to-uwp-behind-the-scenes#appdata-operations-on-windows-10-version-1903-and-later).

## Windows permissions

Screeny runs as a full-trust desktop app, so it can track usage in the background. Windows doesn't limit Screeny to its own folder. Windows file permissions control access to Screeny's files, so other software or people with enough access can read them.

## Contact

For privacy questions, contact the developer through the [Screeny GitHub repository](https://github.com/ArnoGevorkyan/Screeny).
