using Azure.AI.Projects;
using Azure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RepairPlanner;
using RepairPlanner.Models;
using RepairPlanner.Services;

var endpoint = RequireEnvironmentVariable("AZURE_AI_PROJECT_ENDPOINT");
var modelDeploymentName = RequireEnvironmentVariable("MODEL_DEPLOYMENT_NAME");
var cosmosEndpoint = RequireEnvironmentVariable("COSMOS_ENDPOINT");
var cosmosKey = RequireEnvironmentVariable("COSMOS_KEY");
var cosmosDatabaseName = RequireEnvironmentVariable("COSMOS_DATABASE_NAME");

var services = new ServiceCollection();

services.AddLogging(builder =>
{
	builder.AddSimpleConsole(options =>
	{
		options.TimestampFormat = "HH:mm:ss ";
		options.SingleLine = true;
	});
	builder.SetMinimumLevel(LogLevel.Information);
});

services.AddSingleton(new AIProjectClient(new Uri(endpoint), new DefaultAzureCredential()));
services.AddSingleton(new CosmosDbOptions
{
	Endpoint = cosmosEndpoint,
	Key = cosmosKey,
	DatabaseName = cosmosDatabaseName
});
services.AddSingleton<CosmosDbService>();
services.AddSingleton<IFaultMappingService, FaultMappingService>();
services.AddSingleton<RepairPlannerAgent>(sp =>
{
	var projectClient = sp.GetRequiredService<AIProjectClient>();
	var cosmosDb = sp.GetRequiredService<CosmosDbService>();
	var faultMapping = sp.GetRequiredService<IFaultMappingService>();
	var logger = sp.GetRequiredService<ILogger<RepairPlannerAgent>>();
	return new RepairPlannerAgent(projectClient, cosmosDb, faultMapping, modelDeploymentName, logger);
});

// await using is like Python's "async with" for async-disposable resources.
await using var provider = services.BuildServiceProvider();

var appLogger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("RepairPlannerProgram");

try
{
	var planner = provider.GetRequiredService<RepairPlannerAgent>();

	await planner.EnsureAgentVersionAsync();

	var sampleFault = new DiagnosedFault
	{
		Id = Guid.NewGuid().ToString("N"),
		FaultId = "FAULT-20260311-001",
		MachineId = "TCP-01",
		FaultType = "curing_temperature_excessive",
		Severity = "high",
		Description = "Curing chamber temperature exceeded threshold for 8 consecutive cycles.",
		DetectedAt = DateTimeOffset.UtcNow
	};

	var workOrder = await planner.PlanAndCreateWorkOrderAsync(sampleFault);

	appLogger.LogInformation("Workflow complete. Created work order: {WorkOrderNumber}, id: {Id}", workOrder.WorkOrderNumber, workOrder.Id);
	appLogger.LogInformation("Assigned technician: {AssignedTo}, estimated duration: {Duration} minutes", workOrder.AssignedTo ?? "<unassigned>", workOrder.EstimatedDuration);
}
catch (Exception ex)
{
	appLogger.LogError(ex, "Repair planning workflow failed.");
	Environment.ExitCode = 1;
}

return;

static string RequireEnvironmentVariable(string name)
{
	var value = Environment.GetEnvironmentVariable(name);
	if (string.IsNullOrWhiteSpace(value))
	{
		throw new InvalidOperationException($"Required environment variable '{name}' is not set.");
	}

	return value;
}
