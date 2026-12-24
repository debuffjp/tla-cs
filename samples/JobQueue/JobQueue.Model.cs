using System.Collections.Generic;
using System.Threading.Tasks;
using TlaCs;

// Each worker sees a job, waits for a lease, then dequeues. Two workers see the same
// single job, and the second Dequeue finds the queue empty.
[TlaModel(Callers = 2)]
public class JobQueue
{
    readonly Queue<int> jobs = new([7]);
    readonly HashSet<int> done = new();

    public async Task WorkAsync()
    {
        if (jobs.Count > 0)
        {
            await LeaseWorkerAsync();
            var job = jobs.Dequeue();
            done.Add(job);
        }
    }

    [Invariant] bool NothingLost() => jobs.Count + done.Count == 1;

    [Stub] Task LeaseWorkerAsync() => Task.CompletedTask;
}
