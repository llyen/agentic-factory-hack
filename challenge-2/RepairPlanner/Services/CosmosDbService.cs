using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;
using RepairPlanner.Models;

namespace RepairPlanner.Services;

public sealed class CosmosDbService : IDisposable
{
    private const string TechniciansContainerName = "Technicians";
    private const string PartsContainerName = "PartsInventory";
    private const string WorkOrdersContainerName = "WorkOrders";

    private readonly CosmosClient _client;
    private readonly Container _techniciansContainer;
    private readonly Container _partsContainer;
    private readonly Container _workOrdersContainer;
    private readonly ILogger<CosmosDbService> _logger;

    public CosmosDbService(CosmosDbOptions options, ILogger<CosmosDbService> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        if (string.IsNullOrWhiteSpace(options.Endpoint))
        {
            throw new ArgumentException("Cosmos endpoint must be provided.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.Key))
        {
            throw new ArgumentException("Cosmos key must be provided.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.DatabaseName))
        {
            throw new ArgumentException("Cosmos database name must be provided.", nameof(options));
        }

        _logger = logger;

        _client = new CosmosClient(options.Endpoint, options.Key, new CosmosClientOptions
        {
            ApplicationName = "RepairPlanner",
            ConnectionMode = ConnectionMode.Gateway
        });

        var database = _client.GetDatabase(options.DatabaseName);
        _techniciansContainer = database.GetContainer(TechniciansContainerName);
        _partsContainer = database.GetContainer(PartsContainerName);
        _workOrdersContainer = database.GetContainer(WorkOrdersContainerName);
    }

    public async Task<IReadOnlyList<Technician>> GetAvailableTechniciansWithSkillsAsync(
        IReadOnlyList<string> requiredSkills,
        CancellationToken ct = default)
    {
        requiredSkills ??= Array.Empty<string>();

        try
        {
            const string queryText = """
                SELECT *
                FROM c
                WHERE c.isAvailable = true
            """;

            var queryDefinition = new QueryDefinition(queryText);
            using var iterator = _techniciansContainer.GetItemQueryIterator<Technician>(queryDefinition);

            var allAvailable = new List<Technician>();
            while (iterator.HasMoreResults)
            {
                var response = await iterator.ReadNextAsync(ct);
                allAvailable.AddRange(response);
            }

            // In-memory filtering keeps query simple and avoids array-construction SQL for every call.
            var requiredSet = new HashSet<string>(requiredSkills, StringComparer.OrdinalIgnoreCase);
            var matched = allAvailable
                .Where(t => t.Skills is not null && requiredSet.All(skill => t.Skills.Contains(skill, StringComparer.OrdinalIgnoreCase)))
                .OrderByDescending(t => t.Skills?.Count ?? 0)
                .ToList();

            _logger.LogInformation(
                "Found {Count} available technicians matching {SkillCount} required skills.",
                matched.Count,
                requiredSet.Count);

            return matched;
        }
        catch (CosmosException ex)
        {
            _logger.LogError(
                ex,
                "Cosmos DB error while querying technicians. Status: {StatusCode}, Message: {Message}",
                ex.StatusCode,
                ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error while querying technicians.");
            throw;
        }
    }

    public async Task<IReadOnlyList<Part>> GetPartsByPartNumbersAsync(
        IReadOnlyList<string> partNumbers,
        CancellationToken ct = default)
    {
        partNumbers ??= Array.Empty<string>();

        if (partNumbers.Count == 0)
        {
            return Array.Empty<Part>();
        }

        try
        {
            const string queryText = "SELECT * FROM c WHERE ARRAY_CONTAINS(@partNumbers, c.partNumber)";
            var queryDefinition = new QueryDefinition(queryText)
                .WithParameter("@partNumbers", partNumbers);

            using var iterator = _partsContainer.GetItemQueryIterator<Part>(queryDefinition);
            var parts = new List<Part>();

            while (iterator.HasMoreResults)
            {
                var response = await iterator.ReadNextAsync(ct);
                parts.AddRange(response);
            }

            _logger.LogInformation("Found {Count} parts for {Requested} requested part numbers.", parts.Count, partNumbers.Count);
            return parts;
        }
        catch (CosmosException ex)
        {
            _logger.LogError(
                ex,
                "Cosmos DB error while querying parts. Status: {StatusCode}, Message: {Message}",
                ex.StatusCode,
                ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error while querying parts.");
            throw;
        }
    }

    public async Task<WorkOrder> CreateWorkOrderAsync(WorkOrder workOrder, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workOrder);

        try
        {
            var response = await _workOrdersContainer.CreateItemAsync(workOrder, new PartitionKey(workOrder.Status), cancellationToken: ct);

            _logger.LogInformation(
                "Created work order {WorkOrderNumber} with id {Id}.",
                response.Resource.WorkOrderNumber,
                response.Resource.Id);

            return response.Resource;
        }
        catch (CosmosException ex)
        {
            _logger.LogError(
                ex,
                "Cosmos DB error while creating work order {WorkOrderNumber}. Status: {StatusCode}, Message: {Message}",
                workOrder.WorkOrderNumber,
                ex.StatusCode,
                ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error while creating work order {WorkOrderNumber}.", workOrder.WorkOrderNumber);
            throw;
        }
    }

    public void Dispose()
    {
        _client.Dispose();
    }
}
