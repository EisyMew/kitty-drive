namespace KittyDrive.Sync.Host;

/// <summary>Aggregate only the app-wide surfaces. Each Explorer root keeps its own status.</summary>
public static class DashboardStatus
{
    public static bool IsSyncing(OpenCfDrive.Core.Control.SyncActivity work) =>
        work.Busy || work.Unsent || work.QueuedWrites || work.Waiting > 0 || work.HeldOpen > 0;

    public static string Overall(string primary, IReadOnlyList<PlaygroundFolder> companions)
    {
        if (primary is "Welcome" or "Paused" or "Starting") return primary;
        var result = primary;
        foreach (var folder in companions)
        {
            var live = folder.Session;
            if (live == null) result = Combine(result, "NeedsHelp");
            else
            {
                var work = live.DisplayActivity;
                var state = live.Policy.DisplayWaiting.Count > 0 ? "ReviewNeeded"
                    : live.CheckError != null || live.HasSyncErrors || work.Failing + work.Conflicts > 0 ? "NeedsHelp"
                    : !live.Engine.IsOnline ? "Offline"
                    : IsSyncing(work) ? "Syncing"
                    : work.Looking ? "Checking" : "Ready";
                result = Combine(result, state);
            }
            if (result == "ReviewNeeded") break;
        }
        return result;
    }

    internal static string Combine(string current, string next)
    {
        static int Rank(string state) => state switch
        {
            "ReviewNeeded" => 5, "NeedsHelp" => 4, "Offline" => 3,
            "Syncing" => 2, "Checking" => 1, _ => 0
        };
        return Rank(next) > Rank(current) ? next : current;
    }
}
