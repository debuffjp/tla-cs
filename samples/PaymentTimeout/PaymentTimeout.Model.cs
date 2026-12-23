using System.Threading.Tasks;
using CsTla;

// Pay with a timeout. When the bank is slow the order is cancelled, but the charge
// keeps running after Task.WhenAny returns and still goes through.
[TlaModel(Callers = 1)]
public class PaymentTimeout
{
    bool cancelled;
    bool charged;
    bool refunded;

    public async Task PayAsync()
    {
        var charge = ChargeAsync();
        var timeout = Task.Delay(5000);
        var first = await Task.WhenAny(charge, timeout);
        if (first == timeout) cancelled = true;
    }

    async Task ChargeAsync()
    {
        await CallBankAsync();
        charged = true;
    }

    [Invariant] bool CancelledOrdersCostNothing() => !(cancelled && charged && !refunded);

    [Stub] Task CallBankAsync() => Task.CompletedTask;
}
