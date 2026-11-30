# Screeny

<a name="about"></a>
<a name="key-features"></a>

Screeny tracks how much time you spend in the apps you use on Windows 11. Tracking works offline and your usage history stays on your device.

## Installation

<a name="-microsoft-store-product-page"></a>

[Install Screeny from the Microsoft Store](https://apps.microsoft.com/detail/9P2XX9PJM3SR?hl=en-us&gl=US&ocid=pdpshare) on Windows 11 x64.

## Usage

- Open Screeny to start tracking time for the app in focus.
- In the date picker, choose a day and select **Done**, or select a preset such as **Last 7 days**. The chart groups usage by hour for a single day and by day for a range.
- The app list shows each app's saved name, such as Microsoft Edge, rather than its process name.
- At the default window size, the top of the app list shows below the summary. Scroll the dashboard or press Tab to reach the rest; a scroll bar appears when you move the pointer over it.
- Short visits count toward your screen time even when an app is omitted from the daily list.
- Unfinished autosaves from older versions don't count as visits in the app list.
- Finished visits that older versions saved as still focused count their saved length in the lists, chart and headline.
- An empty selection stays on the chosen dates. If Screeny can’t read that history, choose the same dates again to retry.
- Select the tracking status button to pause or resume tracking.
- Keep Screeny open while it says **Saving delayed** so it can retry. **Some usage not saved** means your history is incomplete.
- Closing the window leaves Screeny running in the notification area. Right-click the Screeny icon and select **Show** to reopen the window or **Exit** to quit. In builds from this source, Screeny restores the icon when Windows Explorer restarts.

## Privacy

Screeny stores usage history in a local SQLite database and doesn't upload it.

To clear that history, right-click the Screeny icon in the notification area and select **Delete all data…**. Screeny opens its window with **Cancel** as the default action. Only **Delete** clears history; your tracking setting stays the same.

Read the [Screeny privacy policy](PRIVACY.md).

<a name="building-from-source"></a>
<a name="prerequisites"></a>
<a name="build-steps"></a>

## Contributing

- [Build and test from source](docs/development.md)
- [Find your way around the code](docs/architecture.md)
- [Read the repository guidelines](AGENTS.md)

## License

Screeny is licensed under the [Apache License, Version 2.0](LICENSE.md).
