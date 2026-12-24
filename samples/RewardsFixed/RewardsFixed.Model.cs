using System.Threading.Tasks;
using TlaCs;

// The fix: read and write the coins in the same step, after the save.
[TlaModel(Callers = 1)]
public class RewardsFixed
{
    int coins;
    bool granted;
    bool finished;

    public async Task GrantDailyRewardsAsync()
    {
        if (granted) return;
        granted = true;
        await Task.WhenAll(AddCoinsAsync(10), AddCoinsAsync(5));
        finished = true;
    }

    async Task AddCoinsAsync(int amount)
    {
        await SaveProfileAsync();
        coins += amount;
    }

    [Invariant] bool AllCoinsArrive() => !finished || coins == 15;

    [Stub] Task SaveProfileAsync() => Task.CompletedTask;
}
