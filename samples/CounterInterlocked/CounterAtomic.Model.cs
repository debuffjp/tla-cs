using System.Threading;
using CsTla;

// Fixed with Interlocked: the read and the write happen as one step.
[TlaModel(Callers = 2, Interleave = Interleave.AtSharedAccess)]
public class CounterAtomic
{
    int count;
    [Range(0, 3)] int started;
    int finished;

    public void Increment()
    {
        if (Interlocked.Increment(ref started) > 2) return;
        Interlocked.Increment(ref count);
        Interlocked.Increment(ref finished);
    }

    [Invariant] bool NoLostIncrement() => finished < 2 || count == 2;
}
