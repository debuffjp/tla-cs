using System.Threading.Tasks;
using TlaCs;

// The shop from GameShop with three callers and SymmetricCallers: states that differ only in
// which caller is which are checked once. The double-spend is still found.
[TlaModel(Callers = 3, SymmetricCallers = true)]
public class SymmetricShop
{
    int gold = 10;
    int itemsOwned;

    public async Task BuyAsync([Values(4, 6)] int price)
    {
        if (gold < price) return;
        bool reserved = await ReserveItemAsync();
        if (!reserved) return;
        gold -= price;
        itemsOwned++;
    }

    [Invariant] bool NeverNegative() => gold >= 0;

    // The inventory service can say yes or no.
    [Stub] Task<bool> ReserveItemAsync() => Task.FromResult(true);
}
