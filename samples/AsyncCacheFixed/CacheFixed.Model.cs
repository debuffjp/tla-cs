using System.Threading.Tasks;
using CsTla;

// The same cache, fixed: mark the load as pending before the await,
// and keep the result only if nothing invalidated it meanwhile.
[TlaModel(Callers = 2)]
public class CacheFixed
{
    bool cached;
    bool loading;
    int value;
    int version;
    int inFlight;

    public async Task GetOrLoadAsync()
    {
        if (cached || loading) return;
        loading = true;
        inFlight++;
        int seen = version;
        await LoadFromDbAsync();
        inFlight--;
        loading = false;
        if (seen == version)
        {
            value = seen;
            cached = true;
        }
    }

    public void Invalidate()
    {
        if (version >= 2) return;
        version++;
        cached = false;
    }

    [Invariant] bool OneLoadAtATime() => inFlight <= 1;
    [Invariant] bool NeverStale() => !cached || value == version;

    [Stub] Task LoadFromDbAsync() => Task.CompletedTask;
}
