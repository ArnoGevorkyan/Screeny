# Build and test Screeny

## Build on Windows

Use Windows 11 x64 for local development. Screeny is a WinUI 3 desktop app, so a Linux build doesn't replace a Windows build.

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). For the exact SDK version CI uses, check the [Windows build workflow](../.github/workflows/windows-build.yml). The [app project](../ScreenTimeTracker.csproj) declares the target framework, Windows App SDK, and Windows SDK build tools.
2. From the repository root, run the same x64 build command as CI in PowerShell:

   ```powershell
   dotnet build ScreenTimeTracker.sln -p:Platform=x64 -p:GenerateAppxPackageOnBuild=false -p:AppxPackageSigningEnabled=false
   ```

   Pull requests to `master` run this command on a Windows runner. It restores packages and builds the [solution](../ScreenTimeTracker.sln) without generating or signing an MSIX. It doesn't install or launch the app.

## Run the tests

Run these commands from the repository root with the .NET 10 SDK. CI runs both in the same Windows job after the x64 build.

```powershell
dotnet test ScreenTimeTracker.Core.Tests/ScreenTimeTracker.Core.Tests.csproj
dotnet test ScreenTimeTracker.Ledger.Tests/ScreenTimeTracker.Ledger.Tests.csproj
```

The portable core suite checks finalized-only writes, duplicate offers after reopening the ledger, selected-day totals, which executable name new rows save, and retry order after a SQLite write lock. The ledger suite checks that a blocked visit counts once in Today and date ranges before and after commit, that a successful save does not report a new loss when history is already incomplete, that a finished visit an older version saved as focused counts its stored length once in the daily list, chart and range list, and that the daily and range lists show saved app names, with the process name for rows saved without one or with the generic Windows name, and that a temporarily read-only ledger saves the blocked visit and the next one once write access returns. The Windows-only ledger case uses real file sharing to check that the first finalized visit reaches the original ledger before replay.

Both projects use synthetic records and temporary SQLite databases, not the user's ledger. They don't launch WinUI or check native foreground hooks, idle or power messages, UI or tray behavior, packaged startup, or sustained SQLite contention.

If you have the optional local project in the [ignored](../.gitignore) `ScreenTimeTracker.Tests/` directory, also run `dotnet test ScreenTimeTracker.Tests/ScreenTimeTracker.Tests.csproj`. CI does not run it.

## Check packaged behavior

For local packaged debugging, use Visual Studio 2026 with the WinUI application development workload and enable Windows Developer Mode. Open the solution, select `x64`, and choose the **ScreenTimeTracker (MsixPackage)** [launch profile](../Properties/launchSettings.json).

The default signing configuration expects a certificate that isn't in the repo. Use a separate test package and follow [Microsoft's MSIX signing guide](https://learn.microsoft.com/en-us/windows/msix/package/sign-app-package-using-signtool). Leave the Store identity in [Package.appxmanifest](../Package.appxmanifest) unchanged. The CI build doesn't produce a signed package or submit anything to the Store.

Use a disposable Windows profile for checks that can affect saved history. For the paths your change touches, check normal and Windows startup, tracking across app changes, date ranges, deletion, tray show and exit, and suspend and resume. Check packaged launch separately from the build.

For a selected-history read failure, verify that a UI Automation listener receives `LiveRegionChanged` from `HistoryStatus` with the retry text already set. Reading the text and its polite setting is not an event check. Test Narrator speech separately.

To check older history, seed a disposable database with a finalized six-minute visit yesterday and a separate five-minute row for the same app with no end time. Pause tracking, select **Yesterday**, and check that the app list, headline, summary and Most Used all show six minutes, with one bar for the finalized visit. Read the database separately to confirm that neither stored row changed.

## Inspect dependencies

Run these commands from the repository root to list direct references, check for updates, or audit direct and transitive dependencies:

```powershell
dotnet package list --project ScreenTimeTracker.csproj
dotnet package list --project ScreenTimeTracker.csproj --outdated
dotnet package list --project ScreenTimeTracker.csproj --vulnerable --include-transitive
```

See the [repository guidelines](../AGENTS.md) for testing and change requirements.
