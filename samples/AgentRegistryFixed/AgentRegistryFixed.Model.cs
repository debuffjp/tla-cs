using System.Collections.Generic;
using System.Threading.Tasks;
using TlaCs;

// The fix: TryAdd keeps the agent that got there first instead of throwing.
[TlaModel(Callers = 2)]
public class AgentRegistryFixed
{
    readonly Dictionary<string, int> agents = new();

    public async Task SendAsync([Values("writer", "editor")] string agentId)
    {
        if (!agents.ContainsKey(agentId))
        {
            var agent = await CreateAgentAsync(agentId);
            agents.TryAdd(agentId, agent);
        }
    }

    [Invariant] bool OnePerName() => agents.Count <= 2;

    [Stub, Values(1)] Task<int> CreateAgentAsync(string agentId) => Task.FromResult(1);
}
