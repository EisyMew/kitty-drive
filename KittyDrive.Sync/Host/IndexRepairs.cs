using KittyDrive.Sync.Safety;

namespace KittyDrive.Sync.Host;

// Only a failed reconnect can supply an index repair target. Never take
// state files, remote IDs or backup paths from a picker or a command line.
public sealed class IndexProblem
{
    internal IndexProblem(SessionOptions options, string remoteKey) => (Options, RemoteKey) = (options, remoteKey);
    internal SessionOptions Options { get; }
    internal string RemoteKey { get; }
    public string Root => Options.Folder;
}

public sealed class IndexRepair
{
    internal IndexRepair(IndexProblem problem, string ticket) => (Problem, Ticket) = (problem, ticket);
    internal IndexProblem Problem { get; }
    internal string Ticket { get; }
    public string Root => Problem.Root;
}

public sealed partial class Workspace
{
    public IReadOnlyList<IndexProblem> IndexProblems { get; private set; } = [];

    private async Task<DriveSession> OpenSessionAsync(SessionOptions options, IKittyBackend backend,
        IntakePlan? plan, CancellationToken ct)
    {
        try
        {
            var session = await DriveSession.StartAsync(options, backend, plan, ct: ct).ConfigureAwait(false);
            ForgetProblem(options.Folder);
            return session;
        }
        catch (Exception ex) when (plan == null && ex is InvalidDataException or DriveException { Code: "OldState" })
        {
            ForgetProblem(options.Folder);
            IndexProblems = [.. IndexProblems, new(options, backend.RemoteKey)];
            throw new DriveException("IndexFailed", ex);
        }
    }

    private void ForgetProblem(string root)
    {
        if (IndexProblems.Count != 0)
            IndexProblems = IndexProblems.Where(p => p.Root != root).ToArray();
    }

    private void CheckStopped(IndexProblem problem)
    {
        if (!IndexProblems.Contains(problem) || Profile == null ||
            !(Profile.Root == problem.Root ? Session == null :
                Companions.Any(f => f.Root == problem.Root && f.Session == null)))
            throw new DriveException("IndexUnavailable");
    }

    public async Task<IndexRepair> PreviewIndexRepairAsync(IndexProblem problem, CancellationToken ct)
    {
        await changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transition = BeginConnectionChange();
            CheckStopped(problem);
            var ticket = await IndexRecovery.ProbeAsync(problem.Options, problem.RemoteKey, ct).ConfigureAwait(false);
            return new(problem, ticket ?? throw new DriveException("IndexUnavailable"));
        }
        finally { changes.Release(); }
    }

    public async Task<string> RestoreIndexAsync(IndexRepair repair, CancellationToken ct)
    {
        await changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transition = BeginConnectionChange();
            var problem = repair.Problem;
            CheckStopped(problem);
            // The profile may look identical after another instance has already
            // repaired and reopened the drive. Only the verified lease owner can
            // persist the pause, and it must do so before replacing the index.
            void PauseForRepair()
            {
                if (Profile!.Root == problem.Root)
                {
                    if (!Profile.Paused || Profile.CleanPause)
                        SetProfile(Profile with { Paused = true, CleanPause = false });
                }
                else
                {
                    var folder = Companions.Single(f => f.Root == problem.Root);
                    File.WriteAllText(folder.RepairPause, folder.Root);
                }
            }
            var archive = await IndexRecovery.RestoreAsync(problem.Options, problem.RemoteKey, repair.Ticket, ct, PauseForRepair)
                .ConfigureAwait(false);
            ForgetProblem(problem.Root);
            return archive;
        }
        finally { changes.Release(); }
    }
}
