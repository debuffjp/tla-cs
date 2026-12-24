// The fix: catch OperationCanceledException, which a cancel while waiting throws (TaskCanceledException derives from it).
// ILimiter lives in another project; tla-cs makes up what it returns.
using System;
using System.Threading;
using System.Threading.Tasks;

public class RateGate
{
    private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
    private readonly ILimiter _limiter;

    public RateGate(ILimiter limiter) => _limiter = limiter;

    public async Task<bool> EnterAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        bool release = true;
        try
        {
            if (_limiter.MustWait())
            {
                // Let others in while this caller waits, then take the gate again.
                _gate.Release();
                await Task.Delay(10, ct);
                await _gate.WaitAsync(ct);
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            // The gate was given back above, so do not release it twice.
            release = false;
            return false;
        }
        finally
        {
            if (release)
                _gate.Release();
        }
    }
}
