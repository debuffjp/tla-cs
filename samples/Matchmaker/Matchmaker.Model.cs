using System.Threading.Channels;
using System.Threading.Tasks;
using CsTla;

// Players join a bounded queue; matchers take two players each and notify them.
// A matcher notifies the first player before it takes the second.
[TlaModel(Callers = 3)]
public class Matchmaker
{
    readonly Channel<int> queue = Channel.CreateBounded<int>(2);
    int joined;
    int matchers;
    int matches;

    public async Task JoinAsync()
    {
        if (joined >= 2) return;
        joined++;
        await queue.Writer.WriteAsync(joined);
    }

    // At most two matchers run at once, so one caller is always free to join.
    public async Task MatchAsync()
    {
        if (matchers >= 2) return;
        matchers++;
        int first = await queue.Reader.ReadAsync();
        await NotifyAsync(first);
        int second = await queue.Reader.ReadAsync();
        await NotifyAsync(second);
        matches++;
        matchers--;
    }

    [Invariant] bool OneMatchAtMost() => matches <= 1;

    [Stub] Task NotifyAsync(int player) => Task.CompletedTask;
}
