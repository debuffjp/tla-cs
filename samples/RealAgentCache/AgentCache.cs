// An ordinary class with no model attributes, checked as it is with: dotnet tla check AgentCache.cs --class AgentCache
// IAgent and IAgentFactory live in another project; tla-cs makes up their values.
using System.Collections.Generic;
using System.Threading.Tasks;

public class AgentCache
{
    private readonly Dictionary<string, IAgent> _agents = new();
    private readonly IAgentFactory _factory;

    public AgentCache(IAgentFactory factory) => _factory = factory;

    public async Task<IAgent> GetAsync(string id)
    {
        if (_agents.TryGetValue(id, out var agent))
            return agent;

        // Two callers asking for the same new agent both get here, and both await the factory.
        agent = await _factory.CreateAsync(id);
        _agents.Add(id, agent);
        return agent;
    }

    public void Forget(string id) => _agents.Remove(id);
}
