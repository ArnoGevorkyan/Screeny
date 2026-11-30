using System.Collections.Concurrent;

namespace ScreenTimeTracker;

internal static class App
{
    internal static readonly ConcurrentQueue<string> Log = new();

    internal static bool LogException(string eventName, Exception ex)
    {
        Log.Enqueue($"{eventName}: {ex.GetType().Name}");
        return true;
    }
}
