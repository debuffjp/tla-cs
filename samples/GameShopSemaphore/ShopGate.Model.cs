using System.Threading;
using System.Threading.Tasks;
using CsTla;

// The other fix for the game shop: one purchase at a time, with a SemaphoreSlim.
[TlaModel(Callers = 2)]
public class ShopGate
{
    int gold = 10;
    int itemsOwned;
    readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);

    public async Task BuyAsync([Values(4, 6)] int price)
    {
        await gate.WaitAsync();
        try
        {
            if (gold < price) return;
            bool reserved = await ReserveItemAsync();
            if (!reserved) return;
            gold -= price;
            itemsOwned++;
        }
        finally
        {
            gate.Release();
        }
    }

    [Invariant] bool NeverNegative() => gold >= 0;
    [Invariant] bool GateNeverOverReleased() => gate.CurrentCount <= 1;

    [Stub] Task<bool> ReserveItemAsync() => Task.FromResult(true);
}
