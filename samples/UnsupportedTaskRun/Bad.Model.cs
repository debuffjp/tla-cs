using System.Threading.Tasks;
using TlaCs;

// Task.Run starts work on the thread pool; model the work as an async method instead.
[TlaModel]
public class Bad
{
    int saved;

    public async Task SaveAsync()
    {
        await Task.Run(() => saved++);
    }
}
