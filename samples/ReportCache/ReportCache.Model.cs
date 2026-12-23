using System.Threading;
using System.Threading.Tasks;
using CsTla;

// A refresh waits up to 100 ms for the gate, then goes ahead either way and releases
// the gate in finally. A refresh that timed out releases a slot it never took.
[TlaModel(Callers = 2)]
public class ReportCache
{
    readonly SemaphoreSlim gate = new(1, 1);
    int refreshing;

    public async Task RefreshAsync()
    {
        try
        {
            await gate.WaitAsync(100);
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
