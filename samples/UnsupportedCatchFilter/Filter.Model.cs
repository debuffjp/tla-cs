using System;
using System.Threading.Tasks;
using CsTla;

public class TimeoutException2 : Exception { }

[TlaModel]
public class Filter
{
    int retries;

    public async Task CallAsync()
    {
        try { await RemoteAsync(); }
        catch (TimeoutException2) when (retries < 3) { retries++; }
    }

    [Stub, Throws(typeof(TimeoutException2))] Task RemoteAsync() => Task.CompletedTask;
}
