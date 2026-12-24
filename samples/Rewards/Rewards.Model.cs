using System.Threading.Tasks;
using TlaCs;

// Daily rewards add two amounts of coins in parallel. Each branch reads the
// coins, saves the profile, then writes the coins back. One caller is enough.
[TlaModel(Callers = 1)]
public class Rewards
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
        int current = coins;
        await SaveProfileAsync();
        coins = current + amount;
    }

    [Invariant] bool AllCoinsArrive() => !finished || coins == 15;

    [Stub] Task SaveProfileAsync() => Task.CompletedTask;
}
