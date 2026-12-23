using System.Collections.Generic;
using System.Threading.Tasks;
using CsTla;

// Messages create their agent on first use. Two messages for the same new agent both
// miss the dictionary, both create it, and the second Add throws ArgumentException.
[TlaModel(Callers = 2)]
public class AgentRegistry
{
    readonly Dictionary<string, int> agents = new();

    public async Task SendAsync([Values("writer", "editor")] string agentId)
    {
        if (!agents.ContainsKey(agentId))
        {
            var agent = await CreateAgentAsync(agentId);
            agents.Add(agentId, agent);
        }
    }

    [Stub, Values(1)] Task<int> CreateAgentAsync(string agentId) => Task.FromResult(1);
}
