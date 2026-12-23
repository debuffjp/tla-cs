using System.Threading;
using CsTla;

// Thread-pool code: two threads each count once. count++ is a read and a write,
// so another thread can run in between and an increment is lost.
[TlaModel(Callers = 2, Interleave = Interleave.AtSharedAccess)]
public class Counter
{
    int count;
    [Range(0, 3)] int started;
    int finished;

    public void Increment()
    {
        if (Interlocked.Increment(ref started) > 2) return;
        count++;
        Interlocked.Increment(ref finished);
    }

    // Once both calls have finished, both increments must be there.
    [Invariant] bool NoLostIncrement() => finished < 2 || count == 2;
}
