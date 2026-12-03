namespace DocumentControl.Verifier.Services;

public interface IVerifierConfigurator
{
    string GetMasterConnectionString();
    void UpdateNodeStatus(string nodeId, bool isAlive);
}

public class VerifierConfigurator : IVerifierConfigurator
{
    private readonly IConfiguration _configuration;

    public VerifierConfigurator(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public string GetMasterConnectionString()
    {
        return _configuration["Sync:MasterUrl"] ?? "https://sync.internal";
    }

    public void UpdateNodeStatus(string nodeId, bool isAlive)
    {
        // Implementation for updating node status
    }
}
