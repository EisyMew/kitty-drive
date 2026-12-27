using OpenCfDrive.Core.Control;

namespace KittyDrive.Sync;

public static class TransferDashboard
{
    // Keep the display independent of the number of indexed or queued files.
    public static TransferList Merge(params (string Label, TransferList Items)[] roots)
    {
        IEnumerable<Transfer> Rows(bool active)
        {
            foreach (var (label, items) in roots)
                foreach (var item in (active ? items.Active : items.Recent).Take(TransferLog.Capacity))
                    yield return roots.Length == 1 ? item : item with { Path = $"{label}/{item.Path}" };
        }

        var active = Rows(true).Take(TransferLog.Capacity).ToArray();
        var recent = Rows(false).OrderByDescending(t => t.Time).Take(TransferLog.Capacity - active.Length).ToArray();
        return new(active, recent);
    }
}
