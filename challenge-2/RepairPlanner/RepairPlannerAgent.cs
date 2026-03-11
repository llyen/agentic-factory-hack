using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Azure.AI.Projects;
using Azure.AI.Projects.OpenAI;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;
using RepairPlanner.Models;
using RepairPlanner.Services;

namespace RepairPlanner;

public sealed class RepairPlannerAgent(
    AIProjectClient projectClient,
    CosmosDbService cosmosDb,
    IFaultMappingService faultMapping,
    string modelDeploymentName,
    ILogger<RepairPlannerAgent> logger)
{
    private const string AgentName = "RepairPlannerAgent";
    private const string AgentInstructions = """
        You are a Repair Planner Agent for tire manufacturing equipment.
        Generate a repair plan with tasks, timeline, and resource allocation.
        Return the response as valid JSON matching the WorkOrder schema.

        Output JSON with these fields:
        - workOrderNumber, machineId, title, description
        - type: "corrective" | "preventive" | "emergency"
        - priority: "critical" | "high" | "medium" | "low"
        - status, assignedTo (technician id or null), notes
        - estimatedDuration: integer (minutes, e.g. 60 not "60 minutes")
        - partsUsed: [{ partId, partNumber, quantity }]
        - tasks: [{ sequence, title, description, estimatedDurationMinutes (integer), requiredSkills, safetyNotes }]

        IMPORTANT: All duration fields must be integers representing minutes (e.g. 90), not strings.

        Rules:
        - Assign the most qualified available technician
        - Include only relevant parts; empty array if none needed
        - Tasks must be ordered and actionable
        """;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    public async Task EnsureAgentVersionAsync(CancellationToken ct = default)
    {
        var definition = new PromptAgentDefinition(model: modelDeploymentName)
        {
            Instructions = AgentInstructions
        };

        await projectClient.Agents.CreateAgentVersionAsync(
            AgentName,
            new AgentVersionCreationOptions(definition),
            ct);

        logger.LogInformation("Ensured agent version for {AgentName}.", AgentName);
    }

    public async Task<WorkOrder> PlanAndCreateWorkOrderAsync(DiagnosedFault fault, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fault);

        var requiredSkills = faultMapping.GetRequiredSkills(fault.FaultType);
        var requiredPartNumbers = faultMapping.GetRequiredParts(fault.FaultType);

        var technicians = await cosmosDb.GetAvailableTechniciansWithSkillsAsync(requiredSkills, ct);
        var availableParts = await cosmosDb.GetPartsByPartNumbersAsync(requiredPartNumbers, ct);
        var selectedTechnician = technicians.FirstOrDefault();

        var prompt = BuildPlanningPrompt(fault, requiredSkills, requiredPartNumbers, technicians, availableParts, selectedTechnician);

        var agent = projectClient.GetAIAgent(name: AgentName);
        var response = await agent.RunAsync(prompt, thread: null, options: null);
        var responseText = response.Text ?? string.Empty;

        var workOrder = TryDeserializeWorkOrder(responseText) ?? CreateFallbackWorkOrder(fault, requiredSkills, selectedTechnician, availableParts);

        // ??= means "assign if null" (like Python: x = x or default).
        workOrder.Id ??= Guid.NewGuid().ToString("N");
        workOrder.WorkOrderNumber = string.IsNullOrWhiteSpace(workOrder.WorkOrderNumber)
            ? GenerateWorkOrderNumber()
            : workOrder.WorkOrderNumber;
        // ?? means "if null, use this instead" (like Python's "or").
        workOrder.MachineId = string.IsNullOrWhiteSpace(workOrder.MachineId) ? fault.MachineId : workOrder.MachineId;
        workOrder.Status = string.IsNullOrWhiteSpace(workOrder.Status) ? "open" : workOrder.Status;
        workOrder.Priority = string.IsNullOrWhiteSpace(workOrder.Priority) ? PriorityFromSeverity(fault.Severity) : workOrder.Priority;
        workOrder.AssignedTo = string.IsNullOrWhiteSpace(workOrder.AssignedTo)
            ? (selectedTechnician?.TechnicianId ?? selectedTechnician?.Id)
            : workOrder.AssignedTo;
        workOrder.PartsUsed ??= BuildDefaultPartUsage(availableParts);
        workOrder.Tasks ??= BuildDefaultTasks(requiredSkills);

        var persisted = await cosmosDb.CreateWorkOrderAsync(workOrder, ct);

        logger.LogInformation(
            "Created work order {WorkOrderNumber} for fault {FaultId} on machine {MachineId}.",
            persisted.WorkOrderNumber,
            fault.FaultId,
            fault.MachineId);

        return persisted;
    }

    private static WorkOrder? TryDeserializeWorkOrder(string responseText)
    {
        if (string.IsNullOrWhiteSpace(responseText))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<WorkOrder>(responseText, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string BuildPlanningPrompt(
        DiagnosedFault fault,
        IReadOnlyList<string> requiredSkills,
        IReadOnlyList<string> requiredPartNumbers,
        IReadOnlyList<Technician> technicians,
        IReadOnlyList<Part> availableParts,
        Technician? selectedTechnician)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Create a work order JSON for the following diagnosed fault.");
        sb.AppendLine();
        sb.AppendLine("Fault:");
        sb.AppendLine(JsonSerializer.Serialize(fault, JsonOptions));
        sb.AppendLine();
        sb.AppendLine("Required skills:");
        sb.AppendLine(JsonSerializer.Serialize(requiredSkills, JsonOptions));
        sb.AppendLine();
        sb.AppendLine("Requested part numbers:");
        sb.AppendLine(JsonSerializer.Serialize(requiredPartNumbers, JsonOptions));
        sb.AppendLine();
        sb.AppendLine("Available technicians (already filtered by required skills):");
        sb.AppendLine(JsonSerializer.Serialize(technicians, JsonOptions));
        sb.AppendLine();
        sb.AppendLine("Available parts in inventory:");
        sb.AppendLine(JsonSerializer.Serialize(availableParts, JsonOptions));
        sb.AppendLine();
        sb.AppendLine("Preferred assigned technician id (if present):");
        sb.AppendLine(selectedTechnician?.TechnicianId ?? selectedTechnician?.Id ?? "null");
        sb.AppendLine();
        sb.AppendLine("Return only valid JSON for WorkOrder. No markdown.");

        return sb.ToString();
    }

    private static WorkOrder CreateFallbackWorkOrder(
        DiagnosedFault fault,
        IReadOnlyList<string> requiredSkills,
        Technician? selectedTechnician,
        IReadOnlyList<Part> availableParts)
    {
        return new WorkOrder
        {
            Id = Guid.NewGuid().ToString("N"),
            WorkOrderNumber = GenerateWorkOrderNumber(),
            MachineId = fault.MachineId,
            Title = $"Repair plan for {fault.FaultType}",
            Description = string.IsNullOrWhiteSpace(fault.Description)
                ? $"Diagnosed fault: {fault.FaultType}."
                : fault.Description,
            Type = "corrective",
            Priority = PriorityFromSeverity(fault.Severity),
            Status = "open",
            AssignedTo = selectedTechnician?.TechnicianId ?? selectedTechnician?.Id,
            Notes = "Fallback plan generated because agent response was empty or invalid JSON.",
            EstimatedDuration = 120,
            PartsUsed = BuildDefaultPartUsage(availableParts),
            Tasks = BuildDefaultTasks(requiredSkills),
            CreatedAt = DateTimeOffset.UtcNow
        };
    }

    private static List<WorkOrderPartUsage> BuildDefaultPartUsage(IReadOnlyList<Part> availableParts)
    {
        return availableParts
            .Select(p => new WorkOrderPartUsage
            {
                PartId = p.Id,
                PartNumber = p.PartNumber,
                Quantity = 1
            })
            .ToList();
    }

    private static List<RepairTask> BuildDefaultTasks(IReadOnlyList<string> requiredSkills)
    {
        return new List<RepairTask>
        {
            new()
            {
                Sequence = 1,
                Title = "Inspect fault condition",
                Description = "Inspect the affected subsystem and confirm root fault condition.",
                EstimatedDurationMinutes = 30,
                RequiredSkills = requiredSkills.ToList(),
                SafetyNotes = "Follow lockout/tagout procedure before inspection."
            },
            new()
            {
                Sequence = 2,
                Title = "Perform repair and validation",
                Description = "Perform corrective repair, then validate machine operation and quality checks.",
                EstimatedDurationMinutes = 90,
                RequiredSkills = requiredSkills.ToList(),
                SafetyNotes = "Use PPE and restore guards before restart."
            }
        };
    }

    private static string PriorityFromSeverity(string? severity)
    {
        return severity?.ToLowerInvariant() switch
        {
            "critical" => "critical",
            "high" => "high",
            "medium" => "medium",
            "low" => "low",
            _ => "medium"
        };
    }

    private static string GenerateWorkOrderNumber()
    {
        return $"WO-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Random.Shared.Next(100, 999)}";
    }
}