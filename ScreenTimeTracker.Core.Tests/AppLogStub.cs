using System.Collections.Concurrent;

namespace ScreenTimeTracker;

internal static class App
{
    internal static readonly ConcurrentQueue<string> Log = new();

    internal static bool LogException(string eventName, Exception ex) =>
        WriteToLog($"{eventName}: {ex.GetType().Name}");

    internal static bool WriteToLog(string message)
    {
        Log.Enqueue(message);
        return true;
    }
}
