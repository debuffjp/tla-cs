using System.Threading.Tasks;
using TlaCs;

// Matchmaking: players join after loading their profile; the matcher starts a
// match when two are waiting. [Fair] says the matcher keeps running.
[TlaModel(Callers = 2)]
public class LobbyFair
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
