using System.Collections.Generic;
using System.Threading.Tasks;
using CsTla;

// The fix: loop over a copy, so a new subscriber waits for the next round.
[TlaModel(Callers = 1)]
public class NotifierFixed
{
    [MaxCount(2)] readonly List<int> subscribers = new();

    public void Subscribe([Range(1, 2)] int id)
    {
        if (!subscribers.Contains(id)) subscribers.Add(id);
    }

    public async Task NotifyAllAsync()
    {
        foreach (var id in subscribers.ToArray())
            await SendAsync(id);
    }

    [Stub] Task SendAsync(int id) => Task.CompletedTask;
}
