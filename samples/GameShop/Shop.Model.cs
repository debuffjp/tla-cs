using System.Threading.Tasks;
using CsTla;

// A game shop. Buying checks the player's gold, then awaits the inventory
// service before taking the gold. Two purchases can both pass the check.
[TlaModel(Callers = 2)]
public class Shop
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
