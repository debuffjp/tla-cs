using System.Threading.Channels;
using System.Threading.Tasks;
using TlaCs;

[TlaModel]
public class Unbounded
{
    readonly Channel<int> queue = Channel.CreateUnbounded<int>();

    public async Task SendAsync() { await queue.Writer.WriteAsync(1); }
}
