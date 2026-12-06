using Prudence.Domain.Common;

namespace Prudence.Domain.Predictions;

public static class PredictionKinds
{
    /// <summary>Days from creation to completion of a work item (regression).</summary>
    public const string CompletionTime = "completion_time";
    /// <summary>Probability that a work item with a due date finishes after it (classification).</summary>
    public const string DeadlineRisk = "deadline_risk";
    /// <summary>New work items per week in a project or repository (time-series forecast).</summary>
    public const string IntakeVolume = "intake_volume";

    public static readonly string[] All = [CompletionTime, DeadlineRisk, IntakeVolume];
}

public static class ModelStatuses
{
    public const string Ready = "ready";
    public const string InsufficientData = "insufficient_data";
    public const string Failed = "failed";
}

/// <summary>
/// One training of one prediction kind for one organization. Versions are kept so live accuracy can be compared across
/// them; only the latest ready version is active. The serialized model is signed by the ML service that produced it.
/// </summary>
public sealed class PredictionModel : Entity, ITenantScoped
{
    private PredictionModel() { }
    public PredictionModel(Guid organizationId, string kind, int version, DateTimeOffset now)
    { OrganizationId = organizationId; Kind = kind; Version = version; TrainedAt = now; }

    public Guid OrganizationId { get; private set; }
    public string Kind { get; private set; } = "";
    public int Version { get; private set; }
    public string Status { get; set; } = ModelStatuses.Failed;
    public bool Active { get; set; }
    public string? Algorithm { get; set; }
    /// <summary>Validation metrics (baseline vs model, folds, interval coverage…), as returned by the ML service.</summary>
    public string Metrics { get; set; } = "{}";
    /// <summary>Feature names, medians and permutation importances.</summary>
    public string Features { get; set; } = "{}";
    /// <summary>What went in: rows, exclusions with reasons, data window.</summary>
    public string DataSummary { get; set; } = "{}";
    public int Rows { get; set; }
    public string? Reason { get; set; }
    public byte[]? Blob { get; set; }
    public string? Signature { get; set; }
    public string? Versions { get; set; }
    public long DurationMs { get; set; }
    public DateTimeOffset TrainedAt { get; private set; }
    public Guid? TrainedByUserId { get; set; }
}

public static class PredictionStatuses
{
    public const string Open = "open";
    public const string Resolved = "resolved";
    /// <summary>The subject disappeared or was cancelled, so there is no outcome to compare with.</summary>
    public const string Void = "void";
}

/// <summary>
/// A single prediction as it was made, kept unchanged so it can later be compared with what actually happened.
/// </summary>
public sealed class Prediction : Entity, ITenantScoped
{
    private Prediction() { }
    public Prediction(Guid organizationId, string kind, Guid subjectId, DateTimeOffset madeAt)
    { OrganizationId = organizationId; Kind = kind; SubjectId = subjectId; MadeAt = madeAt; }

    public Guid OrganizationId { get; private set; }
    public string Kind { get; private set; } = "";
    public Guid? ModelId { get; set; }
    public int? ModelVersion { get; set; }
    /// <summary>The work item, or the project/repository for volume forecasts.</summary>
    public Guid SubjectId { get; private set; }
    /// <summary>model (statistical model) or history (descriptive statistic when no model is reliable yet).</summary>
    public string Basis { get; set; } = "model";
    public DateTimeOffset MadeAt { get; private set; }
    /// <summary>For volume forecasts: the start of the predicted week. For completion: the estimated completion date.</summary>
    public DateTimeOffset? TargetDate { get; set; }
    public double? Value { get; set; }
    public double? Lower { get; set; }
    public double? Upper { get; set; }
    public double? Probability { get; set; }
    public string Unit { get; set; } = "";
    public string Factors { get; set; } = "[]";
    public string FeaturesHash { get; set; } = "";
    public string Status { get; set; } = PredictionStatuses.Open;
    public double? Actual { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public double? AbsoluteError { get; set; }
    public bool? WithinInterval { get; set; }
    public string? Note { get; set; }
}

/// <summary>A decision simulation for one project or repository: a baseline and any number of alternative scenarios.</summary>
public sealed class Simulation : Entity, ITenantScoped
{
    private Simulation() { }
    public Simulation(Guid organizationId, string name, Guid containerId, Guid? createdBy, DateTimeOffset now)
    { OrganizationId = organizationId; Name = name; ContainerId = containerId; CreatedByUserId = createdBy; CreatedAt = now; UpdatedAt = now; }

    public Guid OrganizationId { get; private set; }
    public string Name { get; set; } = "";
    public Guid ContainerId { get; private set; }
    public Guid? CreatedByUserId { get; private set; }
    public Guid? ClonedFromId { get; set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class SimulationScenario : Entity, ITenantScoped
{
    private SimulationScenario() { }
    public SimulationScenario(Guid organizationId, Guid simulationId, string name, bool isBaseline, DateTimeOffset now)
    { OrganizationId = organizationId; SimulationId = simulationId; Name = name; IsBaseline = isBaseline; CreatedAt = now; }

    public Guid OrganizationId { get; private set; }
    public Guid SimulationId { get; private set; }
    public string Name { get; set; } = "";
    public bool IsBaseline { get; private set; }
    /// <summary>JSON: deadline, capacity change, removed/added scope, resolved dependencies, prioritised items, delay, assumed throughput.</summary>
    public string Parameters { get; set; } = "{}";
    /// <summary>JSON result of the last computation (percentiles, probability, per-item estimates, histogram, assumptions).</summary>
    public string Result { get; set; } = "{}";
    /// <summary>Fingerprint of the input data used, to flag results computed on data that has since changed.</summary>
    public string DataHash { get; set; } = "";
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? ComputedAt { get; set; }
}
