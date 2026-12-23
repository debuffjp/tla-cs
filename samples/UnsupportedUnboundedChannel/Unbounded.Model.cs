using System.Threading.Channels;
using System.Threading.Tasks;
using CsTla;

[TlaModel]
public class Unbounded
{
    readonly Channel<int> queue = Channel.CreateUnbounded<int>();

    public async Task SendAsync() { await queue.Writer.WriteAsync(1); }
}
