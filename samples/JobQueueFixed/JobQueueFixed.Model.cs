using System.Collections.Generic;
using System.Threading.Tasks;
using TlaCs;

// The fix: after the await, take the job only if it is still there.
[TlaModel(Callers = 2)]
public class JobQueueFixed
{
    readonly Queue<int> jobs = new([7]);
    readonly HashSet<int> done = new();

    public async Task WorkAsync()
    {
        if (jobs.Count > 0)
        {
            await LeaseWorkerAsync();
            if (jobs.TryDequeue(out var job)) done.Add(job);
        }
    }

    [Invariant] bool NothingLost() => jobs.Count + done.Count == 1;

    [Stub] Task LeaseWorkerAsync() => Task.CompletedTask;
}
