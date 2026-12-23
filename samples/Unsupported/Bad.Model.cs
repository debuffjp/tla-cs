using System.Threading.Tasks;
using CsTla;

// Translation errors point at the line and say what to do.
[TlaModel]
public class Bad
{
    double rate = 0.5;

    public async Task RenameAsync() { await Task.Yield(); }
}
