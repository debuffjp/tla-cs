using System.Threading;
using TlaCs;

// The locked counter from CounterLock with three callers and SymmetricCallers. The lock records
// which caller holds it, and that still works when callers are names.
[TlaModel(Callers = 3, Interleave = Interleave.AtSharedAccess, SymmetricCallers = true)]
public class SymmetricCounter
{
    int count;
    [Range(0, 4)] int started;
    int finished;
    readonly object gate = new object();

    public void Increment()
    {
        if (Interlocked.Increment(ref started) > 3) return;
        lock (gate)
        {
            count++;
        }
        Interlocked.Increment(ref finished);
    }

    [Invariant] bool NoLostIncrement() => finished < 3 || count == 3;
}
