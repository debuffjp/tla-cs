using System.Threading;
using System.Threading.Tasks;
using TlaCs;

// The fix: give up when the wait times out, and release only a slot that was taken.
[TlaModel(Callers = 2)]
public class ReportCacheFixed
{
    readonly SemaphoreSlim gate = new(1, 1);
    int refreshing;

    public async Task RefreshAsync()
    {
        var entered = await gate.WaitAsync(100);
        if (!entered) return;
        try
        {
            refreshing++;
            await LoadReportAsync();
            refreshing--;
        }
        finally
        {
            gate.Release();
        }
    }

    [Invariant] bool OneAtATime() => refreshing <= 1;

    [Stub] Task LoadReportAsync() => Task.CompletedTask;
}
