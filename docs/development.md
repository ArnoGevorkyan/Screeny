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

The core suite checks slice finalization, save retries, midnight rollover, and calendar-date report totals. The ledger suite checks save recovery and how reports combine saved, queued, and open visits without counting a visit twice. Its Windows-only case uses real file sharing.

Both projects use synthetic records and temporary SQLite databases, not the user's ledger. The tracking tests simulate foreground and idle observations and clock changes without launching WinUI.

If you have the optional local project in the [ignored](../.gitignore) `ScreenTimeTracker.Tests/` directory, also run `dotnet test ScreenTimeTracker.Tests/ScreenTimeTracker.Tests.csproj`. CI does not run it.

## Run Windows journeys

[Journeys](../.github/workflows/journeys.yml) runs on pull requests to `master`, pushes to `master`, and nightly. To rerun it on demand, choose **Actions → Journeys → Run workflow** in GitHub. Both jobs run on every trigger.

- **Desktop** launches the unsigned x64 app on a disposable Windows desktop. It checks startup (including with a damaged history file), foreground visits and their local executable names, manual clock changes in both directions, idle, and Pause. It also checks date presets and first-day selection by pointer and keyboard, ranking, long visits, both New York daylight saving transitions, save recovery, Reset under a SQLite write lock, and tray Exit.
  It also checks SQLite at the window's end-session callback boundary without signing out Windows.
  The launch feedback journey checks the native dialog for a blocked profile lease and an owner activation timeout. It verifies that the same startup paths stay quiet when the app is launched with `--startup`.
  The theme journey measures contrast for the window buttons, chart labels, and date picker caption. It also checks keyboard access after switching themes in one session.
- **FAT32 and exFAT** checks recovery from a failed write on disposable volumes where Windows cannot return the ledger's file ID.

The jobs use synthetic data. A failed check prints the journey and the expected and observed results. Desktop observations are kept for seven days.

## Check packaged behavior

For local packaged debugging, use Visual Studio 2026 with the WinUI application development workload and enable Windows Developer Mode. Open the solution, select `x64`, and choose the **ScreenTimeTracker (MsixPackage)** [launch profile](../Properties/launchSettings.json).

The default signing configuration expects a certificate that isn't in the repo. Use a separate test package and follow [Microsoft's MSIX signing guide](https://learn.microsoft.com/en-us/windows/msix/package/sign-app-package-using-signtool). Leave the Store identity in [Package.appxmanifest](../Package.appxmanifest) unchanged. The CI build doesn't produce a signed package or submit anything to the Store.

Journeys does not install a package or simulate suspend and resume. Use a disposable Windows profile to check packaged launch, Windows sign-in startup, and power transitions when those paths change.

## Inspect dependencies

Run these commands from the repository root to list direct references, check for updates, or audit direct and transitive dependencies:

```powershell
dotnet package list --project ScreenTimeTracker.csproj
dotnet package list --project ScreenTimeTracker.csproj --outdated
dotnet package list --project ScreenTimeTracker.csproj --vulnerable --include-transitive
```

See the [repository guidelines](../AGENTS.md) for testing and change requirements.
