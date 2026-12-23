using System.Threading.Tasks;
using CsTla;

// Strings are labels: compare them and use them as keys, but don't build them.
[TlaModel]
public class Bad
{
    string owner = "";

    public async Task ClaimAsync([Values("alpha", "beta")] string me)
    {
        owner = "worker-" + me;
        await Task.Yield();
    }
}
