using System.Diagnostics;
using System.Threading.Tasks;
using CsTla;

// The fix: claim the job before the first await, so the check and the claim happen together.
[TlaModel(Callers = 2)]
public class LeaseFixed
{
    string? owner;

    public async Task RunAsync([Values("alpha", "beta")] string me)
    {
        if (owner == null)
        {
            owner = me;
            await LoadSettingsAsync();
            await DoWorkAsync();
            Debug.Assert(owner == me, "another worker took the job");
        }
    }

    [Stub] Task LoadSettingsAsync() => Task.CompletedTask;
    [Stub] Task DoWorkAsync() => Task.CompletedTask;
}
