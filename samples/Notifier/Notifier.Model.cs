using System.Collections.Generic;
using System.Threading.Tasks;
using CsTla;

// NotifyAllAsync awaits inside its foreach. A Subscribe that lands during the await
// changes the list, and the next MoveNext throws InvalidOperationException.
[TlaModel(Callers = 1)]
public class Notifier
{
    [MaxCount(2)] readonly List<int> subscribers = new();

    public void Subscribe([Range(1, 2)] int id)
    {
        if (!subscribers.Contains(id)) subscribers.Add(id);
    }

    public async Task NotifyAllAsync()
    {
        foreach (var id in subscribers)
            await SendAsync(id);
    }

    [Stub] Task SendAsync(int id) => Task.CompletedTask;
}
