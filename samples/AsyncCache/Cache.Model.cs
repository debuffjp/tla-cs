using System.Threading.Tasks;
using TlaCs;

// An async cache with two callers. A load is in flight across the await,
// and Invalidate can run while it is.
[TlaModel(Callers = 2)]
public class Cache
{
    bool cached;
    int value;
    int version;
    int inFlight;

    public async Task GetOrLoadAsync()
    {
        if (cached) return;
        inFlight++;
        int seen = version;
        await LoadFromDbAsync();
        inFlight--;
        value = seen;
        cached = true;
    }

    public void Invalidate()
    {
        if (version >= 2) return;
        version++;
        cached = false;
    }

    // Two loads at once is a stampede.
    [Invariant] bool OneLoadAtATime() => inFlight <= 1;

    // A cached value must be the latest version.
    [Invariant] bool NeverStale() => !cached || value == version;

    [Stub] Task LoadFromDbAsync() => Task.CompletedTask;
}
