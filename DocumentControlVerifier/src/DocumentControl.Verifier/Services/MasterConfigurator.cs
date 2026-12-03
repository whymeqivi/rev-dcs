namespace DocumentControl.Verifier.Services;

public interface IMasterConfigurator
{
    void AddNode(string nodeId, string nodeAddress);
    void RemoveNode(string nodeId);
    IEnumerable<string> GetNodes();
}

public class MasterConfigurator : IMasterConfigurator
{
    private readonly Dictionary<string, string> _nodes = new();

    public void AddNode(string nodeId, string nodeAddress)
    {
        _nodes[nodeId] = nodeAddress;
    }

    public void RemoveNode(string nodeId)
    {
        _nodes.Remove(nodeId);
    }

    public IEnumerable<string> GetNodes()
    {
        return _nodes.Keys;
    }
}
