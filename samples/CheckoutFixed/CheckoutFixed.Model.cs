using System;
using System.Threading.Tasks;
using TlaCs;

public class PaymentDeclinedException : Exception { }

// The fix: a declined card puts the item back, and finally always clears the reservation.
[TlaModel(Callers = 2)]
public class CheckoutFixed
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
            sold++;
        }
        catch (PaymentDeclinedException)
        {
            stock++;
        }
        finally
        {
            reserved--;
        }
    }

    [Invariant] bool NoItemLost() => stock + reserved + sold == 1;

    [Stub, Throws(typeof(PaymentDeclinedException))] Task ChargeCardAsync() => Task.CompletedTask;
}
