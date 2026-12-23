using System.Threading.Tasks;
using CsTla;

// Translation errors point at the line and say what to do.
[TlaModel]
public class Bad
{
    string name = "";

    public async Task RenameAsync() { await Task.Yield(); }
}
