using System;
using System.Threading.Tasks;
using TlaCs;

public class InsufficientFundsException : Exception { }

// A transfer reads the balance through one async helper and debits through another.
// The balance can change between the two.
[TlaModel(Callers = 2)]
public class Wallet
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
        balance -= amount;
    }

    [Invariant] bool NeverOverdrawn() => balance >= 0;

    [Stub] Task AuditLogAsync() => Task.CompletedTask;
}
