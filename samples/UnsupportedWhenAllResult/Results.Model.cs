using System.Threading.Tasks;
using TlaCs;

[TlaModel]
public class Results
{
    int total;

    public async Task SumAsync()
    {
        var parts = await Task.WhenAll(PartAsync(), PartAsync());
        total = parts[0] + parts[1];
    }

    async Task<int> PartAsync() { await Task.Yield(); return 1; }
}
