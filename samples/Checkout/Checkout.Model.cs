using System;
using System.Threading.Tasks;
using CsTla;

public class PaymentDeclinedException : Exception { }

// One item in stock. Buying reserves it, charges the card, then marks it sold.
// The card can be declined; the catch block forgets to put the item back.
[TlaModel(Callers = 2)]
public class Checkout
{
    int stock = 1;
    int reserved;
    int sold;

    public async Task BuyAsync()
    {
        if (stock == 0) return;
        stock--;
        reserved++;
        try
        {
            await ChargeCardAsync();
            reserved--;
            sold++;
        }
        catch (PaymentDeclinedException)
        {
            reserved--;
        }
    }

    // Every item is in stock, reserved or sold.
    [Invariant] bool NoItemLost() => stock + reserved + sold == 1;

    [Stub, Throws(typeof(PaymentDeclinedException))] Task ChargeCardAsync() => Task.CompletedTask;
}
