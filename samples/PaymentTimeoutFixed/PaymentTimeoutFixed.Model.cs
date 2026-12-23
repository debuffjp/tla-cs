using System.Threading.Tasks;
using CsTla;

// The fix: after a timeout, wait for the charge to settle and refund it if it went through.
[TlaModel(Callers = 1)]
public class PaymentTimeoutFixed
{
    bool cancelled;
    bool charged;
    bool refunded;

    public async Task PayAsync()
    {
        var charge = ChargeAsync();
        var timeout = Task.Delay(5000);
        var first = await Task.WhenAny(charge, timeout);
        if (first == timeout)
        {
            await charge;
            if (charged) refunded = true;
            cancelled = true;
        }
    }

    async Task ChargeAsync()
    {
        await CallBankAsync();
        charged = true;
    }

    [Invariant] bool CancelledOrdersCostNothing() => !(cancelled && charged && !refunded);

    [Stub] Task CallBankAsync() => Task.CompletedTask;
}
