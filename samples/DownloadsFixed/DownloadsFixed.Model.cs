using System;
using System.Threading;
using System.Threading.Tasks;
using TlaCs;

// The fix: catch OperationCanceledException, the base type, which covers both kinds of cancel.
[TlaModel(Callers = 2)]
public class DownloadsFixed
{
    readonly SemaphoreSlim slots = new(1, 1);

    public async Task DownloadAsync(CancellationToken ct)
    {
        try
        {
            await slots.WaitAsync(ct);
        }
        catch (OperationCanceledException)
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
