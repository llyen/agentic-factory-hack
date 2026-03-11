namespace RepairPlanner.Services;

public sealed class CosmosDbOptions
{
    public string Endpoint { get; init; } = string.Empty;
    public string Key { get; init; } = string.Empty;
    public string DatabaseName { get; init; } = string.Empty;
}
