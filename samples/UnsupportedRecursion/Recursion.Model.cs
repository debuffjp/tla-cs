using System.Threading.Tasks;
using CsTla;

[TlaModel]
public class Recursion
{
    int depth;

    public async Task WalkAsync() { await StepAsync(); }

    async Task StepAsync()
    {
        depth++;
        await Task.Yield();
        await StepAsync();
    }
}
