using System.Diagnostics;
using System.Threading.Tasks;
using TlaCs;

// A worker claims the job by writing its name once it has seen that nobody has.
// Both workers look before either writes, so both think the job is theirs.
[TlaModel(Callers = 2)]
public class Lease
{
    string? owner;

    public async Task RunAsync([Values("alpha", "beta")] string me)
    {
        if (owner == null)
        {
            await LoadSettingsAsync();
            owner = me;
            await DoWorkAsync();
            Debug.Assert(owner == me, "another worker took the job");
        }
    }

    [Stub] Task LoadSettingsAsync() => Task.CompletedTask;
    [Stub] Task DoWorkAsync() => Task.CompletedTask;
}
