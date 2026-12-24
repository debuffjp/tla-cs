using System.Threading.Tasks;
using TlaCs;

// The fix: check the gold again after the await, in the same step that takes it.
[TlaModel(Callers = 2)]
public class ShopFixed
{
    int gold = 10;
    int itemsOwned;

    public async Task BuyAsync([Values(4, 6)] int price)
    {
        if (gold < price) return;
        bool reserved = await ReserveItemAsync();
        if (!reserved || gold < price) return;
        gold -= price;
        itemsOwned++;
    }

    [Invariant] bool NeverNegative() => gold >= 0;

    [Stub] Task<bool> ReserveItemAsync() => Task.FromResult(true);
}
