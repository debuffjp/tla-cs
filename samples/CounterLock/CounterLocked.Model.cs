using System.Threading;
using TlaCs;

// Fixed with a lock: other threads wait while one is inside.
[TlaModel(Callers = 2, Interleave = Interleave.AtSharedAccess)]
public class CounterLocked
{
    int count;
    [Range(0, 3)] int started;
    int finished;
    readonly object gate = new object();

    public void Increment()
    {
        if (Interlocked.Increment(ref started) > 2) return;
        lock (gate)
        {
            count++;
        }
        Interlocked.Increment(ref finished);
    }

    [Invariant] bool NoLostIncrement() => finished < 2 || count == 2;
}
