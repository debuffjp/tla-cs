using System;
using System.Threading.Tasks;
using TlaCs;

public class InsufficientFundsException : Exception { }

// The fix: DebitAsync checks the balance in the same step that takes the money,
// and throws if it is short; the exception reaches the caller's catch.
[TlaModel(Callers = 2)]
public class WalletFixed
{
    int balance = 10;
    [Range(0, 2)] int declined;

    public async Task TransferAsync([Values(6)] int amount)
    {
        try
        {
            int available = await GetBalanceAsync();
            if (available < amount) throw new InsufficientFundsException();
            await DebitAsync(amount);
        }
        catch (InsufficientFundsException)
        {
            declined++;
        }
    }

    async Task<int> GetBalanceAsync()
    {
        await AuditLogAsync();
        return balance;
    }

    async Task DebitAsync(int amount)
    {
        await AuditLogAsync();
        if (balance < amount) throw new InsufficientFundsException();
        balance -= amount;
    }

    [Invariant] bool NeverOverdrawn() => balance >= 0;

    [Stub] Task AuditLogAsync() => Task.CompletedTask;
}
