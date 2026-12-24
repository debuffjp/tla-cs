// The fix: after the await, use the agent another caller stored in the meantime.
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

        agent = await _factory.CreateAsync(id);
        if (_agents.TryGetValue(id, out var stored))
            return stored;
        _agents.Add(id, agent);
        return agent;
    }

    public void Forget(string id) => _agents.Remove(id);
}
