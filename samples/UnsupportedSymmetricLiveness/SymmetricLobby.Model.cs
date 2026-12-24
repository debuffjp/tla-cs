using System.Threading.Tasks;
using TlaCs;

// SymmetricCallers with a liveness property: refused, because with symmetry TLC can miss a
// broken [LeadsTo] or [Eventually].
[TlaModel(Callers = 2, SymmetricCallers = true)]
public class SymmetricLobby
{
    int waiting;

    public async Task JoinAsync()
    {
        await LoadProfileAsync();
        if (waiting < 2) waiting++;
    }

    [Fair] public void MatchPlayers()
    {
        if (waiting < 2) return;
        waiting -= 2;
    }

    // A full lobby must always empty out again.
    [LeadsTo(nameof(Empty))] bool Full() => waiting == 2;
    bool Empty() => waiting == 0;

    [Stub] Task LoadProfileAsync() => Task.CompletedTask;
}
