using System.Threading.Channels;
using System.Threading.Tasks;
using TlaCs;

// The fix: take both players in one step with TryRead, and put a lone player back.
[TlaModel(Callers = 3)]
public class MatchmakerFixed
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
        if (!queue.Reader.TryRead(out int first)) { matchers--; return; }
        if (!queue.Reader.TryRead(out int second))
        {
            queue.Writer.TryWrite(first);
            matchers--;
            return;
        }
        await NotifyAsync(first);
        await NotifyAsync(second);
        matches++;
        matchers--;
    }

    [Invariant] bool OneMatchAtMost() => matches <= 1;

    [Stub] Task NotifyAsync(int player) => Task.CompletedTask;
}
