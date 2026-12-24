using System.Threading;
using System.Threading.Tasks;
using TlaCs;

// A download waits for a free slot and skips itself if it is cancelled first. It catches
// TaskCanceledException, but a cancel that lands while the wait is pending throws
// OperationCanceledException, so the catch misses it.
[TlaModel(Callers = 2)]
public class Downloads
{
    readonly SemaphoreSlim slots = new(1, 1);

    public async Task DownloadAsync(CancellationToken ct)
    {
        try
        {
            await slots.WaitAsync(ct);
        }
        catch (TaskCanceledException)
        {
            return;
        }
        try
        {
            await FetchAsync();
        }
        finally
        {
            slots.Release();
        }
    }

    [Stub] Task FetchAsync() => Task.CompletedTask;
}
