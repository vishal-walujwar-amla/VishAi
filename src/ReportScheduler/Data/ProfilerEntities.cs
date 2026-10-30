namespace ReportScheduler.Data;

// SQL Profiler, SP Diagnostics and the reviewed-fix workflow. Tables are created by the versioned migration "prof-001-profiler" in
// DbaMigrations (not by EF); EF only maps them.

/// <summary>A database the profiler works with: an existing connection (registered server "m:" or saved migration connection "c:"), one database and its environment label.</summary>
public sealed class ProfilerTarget
{
    public int Id { get; set; }
    public string ConnRef { get; set; } = "";
    public string DatabaseName { get; set; } = "";
    public string Environment { get; set; } = "Development";
    public string? Notes { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>One Extended Events capture owned by this application (XE session name <c>VishAi_Prof_...</c>).</summary>
public sealed class ProfilerSession
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public string Name { get; set; } = "";
    public string XeName { get; set; } = "";
    public string Mode { get; set; } = "standard";
    public string Scope { get; set; } = "{}";
    public string? Platform { get; set; }
    public string? XeScope { get; set; }
    public string State { get; set; } = "Created";
    public DateTime CreatedUtc { get; set; }
    public DateTime? StartedUtc { get; set; }
    public DateTime? EndsUtc { get; set; }
    public DateTime? StoppedUtc { get; set; }
    public DateTime? LastPollUtc { get; set; }
    public long LastSeq { get; set; }
    public int EventsRead { get; set; }
    public int EventsKept { get; set; }
    public int EventsExcluded { get; set; }
    public long Dropped { get; set; }
    public long Lost { get; set; }
    public bool Truncated { get; set; }
    public int MaxEvents { get; set; }
    public bool Saved { get; set; }
    public string? Error { get; set; }
    public string? CreatedBy { get; set; }
    public string? StoppedBy { get; set; }
    public string? StopReason { get; set; }
    public string? LeaseOwner { get; set; }
    public DateTime? LeaseUntilUtc { get; set; }
    public string? DdlText { get; set; }
}

/// <summary>One captured XE event, normalised. Statement text is stored redacted; the raw text (parameter values) only encrypted.</summary>
public sealed class ProfilerEvent
{
    public long Id { get; set; }
    public long SessionId { get; set; }
    public long Seq { get; set; }
    public DateTime Utc { get; set; }
    public string Kind { get; set; } = "";
    public string? Activity { get; set; }
    public int ActivitySeq { get; set; }
    public int Spid { get; set; }
    public int? ObjectId { get; set; }
    public string? ObjectName { get; set; }
    public long? DurationUs { get; set; }
    public long? CpuUs { get; set; }
    public long? Reads { get; set; }
    public long? Writes { get; set; }
    public long? Rows { get; set; }
    public string? Result { get; set; }
    public int? ErrorNumber { get; set; }
    public int? Severity { get; set; }
    public string? Message { get; set; }
    public string? Statement { get; set; }
    public string? StatementProtected { get; set; }
    public int? Line { get; set; }
    public int? OffsetStart { get; set; }
    public int? OffsetEnd { get; set; }
    public string? App { get; set; }
    public string? Login { get; set; }
    public string? Host { get; set; }
    public string? QueryHash { get; set; }
    public string? PlanHandle { get; set; }
    public string? Tag { get; set; }
}

/// <summary>One logical invocation (a procedure call or a mapped entity database call) built from its events.</summary>
public sealed class ProfilerCall
{
    public long Id { get; set; }
    public long SessionId { get; set; }
    public DateTime Utc { get; set; }
    public string Source { get; set; } = "procedure";
    public string? SchemaName { get; set; }
    public string? ProcName { get; set; }
    public int? ObjectId { get; set; }
    public string? Entity { get; set; }
    public string? Operation { get; set; }
    public string? EntityBasis { get; set; }
    public string? Correlation { get; set; }
    public long? DurationUs { get; set; }
    public long? CpuUs { get; set; }
    public long? Reads { get; set; }
    public long? Writes { get; set; }
    public long? Rows { get; set; }
    public string MetricBasis { get; set; } = "";
    public string Status { get; set; } = "";
    public string? ErrorSummary { get; set; }
    public string? App { get; set; }
    public string? Login { get; set; }
    public int Spid { get; set; }
    public string? Activity { get; set; }
    public int NestedCalls { get; set; }
    public int Statements { get; set; }
    public string? Fingerprint { get; set; }
    public string? ParamsRedacted { get; set; }
    public string? DetailJson { get; set; }
    /// <summary>Execution path: "dbo.A → dbo.B → (dbo.C, dbo.D)".</summary>
    public string? Path { get; set; }
}

/// <summary>Configured entity mapping: entity + operation identified by a procedure, a query fingerprint or a text anchor.</summary>
public sealed class ProfilerEntityMap
{
    public int Id { get; set; }
    public int TargetId { get; set; }
    public string Entity { get; set; } = "";
    public string Operation { get; set; } = "";
    public string Kind { get; set; } = "procedure";
    public string Pattern { get; set; } = "";
    public string? Notes { get; set; }
    public bool Enabled { get; set; } = true;
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; }
}

public sealed class ProfilerAnalysis
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public string SchemaName { get; set; } = "";
    public string ProcName { get; set; } = "";
    public string? DefinitionHash { get; set; }
    public string EngineVersion { get; set; } = "";
    public DateTime Utc { get; set; }
    public string? By { get; set; }
    public long? SessionId { get; set; }
    public string? Unsupported { get; set; }
    public string Summary { get; set; } = "{}";
}

public sealed class ProfilerFinding
{
    public long Id { get; set; }
    public long AnalysisId { get; set; }
    public int TargetId { get; set; }
    public string SchemaName { get; set; } = "";
    public string ProcName { get; set; } = "";
    public string RuleId { get; set; } = "";
    public int RuleVersion { get; set; }
    public string Severity { get; set; } = "";
    public string Confidence { get; set; } = "";
    public string Title { get; set; } = "";
    public string Evidence { get; set; } = "";
    public string EvidenceKind { get; set; } = "";
    public int? Line { get; set; }
    public int? Col { get; set; }
    public string Recommendation { get; set; } = "";
    public string Tradeoffs { get; set; } = "";
    public string Validation { get; set; } = "";
    public string FixSupport { get; set; } = "";
}

/// <summary>A fix work item. Its <see cref="State"/> moves only through <c>FixWorkflow</c>.</summary>
public sealed class ProfilerFix
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public string SchemaName { get; set; } = "";
    public string ProcName { get; set; } = "";
    public string Title { get; set; } = "";
    public string Severity { get; set; } = "";
    public string State { get; set; } = "";
    public string FindingIds { get; set; } = "";
    public long? AnalysisId { get; set; }
    public long? CandidateId { get; set; }
    public long? ApprovedCandidateId { get; set; }
    public long? SessionId { get; set; }
    public long? CallId { get; set; }
    public string Environment { get; set; } = "";
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

public sealed class ProfilerCandidate
{
    public long Id { get; set; }
    public long FixId { get; set; }
    public int Version { get; set; }
    public string Kind { get; set; } = "";
    public string? Author { get; set; }
    public DateTime CreatedUtc { get; set; }
    public string OriginalDefinition { get; set; } = "";
    public string OriginalHash { get; set; } = "";
    public string ProposedDefinition { get; set; } = "";
    public string ProposedHash { get; set; } = "";
    public string ForwardScript { get; set; } = "";
    public string RollbackScript { get; set; } = "";
    public string RollbackLimits { get; set; } = "";
    public string Explanation { get; set; } = "";
    public string RuleIds { get; set; } = "";
    public string Checks { get; set; } = "[]";
    public string Expectations { get; set; } = "{}";
    public bool AnsiNulls { get; set; } = true;
    public bool QuotedIdentifier { get; set; } = true;
}

public sealed class ProfilerTestCase
{
    public long Id { get; set; }
    public long FixId { get; set; }
    public string Name { get; set; } = "";
    public string ParamsJson { get; set; } = "{}";
    public string? CheckQuery { get; set; }
    public bool OrderSensitive { get; set; }
    public bool RollbackAfterRun { get; set; } = true;
    public string? Notes { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; }
}

public sealed class ProfilerTestRun
{
    public long Id { get; set; }
    public long FixId { get; set; }
    public long CandidateId { get; set; }
    public int TestTargetId { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public string? By { get; set; }
    public string Status { get; set; } = "Queued";
    public bool Passed { get; set; }
    public string Result { get; set; } = "{}";
}

/// <summary>Every decision and state change of a fix (the history). Never deleted by the application.</summary>
public sealed class ProfilerFixEvent
{
    public long Id { get; set; }
    public long FixId { get; set; }
    public long? CandidateId { get; set; }
    public DateTime Utc { get; set; }
    public string? UserName { get; set; }
    public string Action { get; set; } = "";
    public string? FromState { get; set; }
    public string? ToState { get; set; }
    public string? Note { get; set; }
    public string? Environment { get; set; }
    public string? Details { get; set; }
}

public sealed class ProfilerDeployment
{
    public long Id { get; set; }
    public long FixId { get; set; }
    public long CandidateId { get; set; }
    public string Kind { get; set; } = "apply";
    public int TargetId { get; set; }
    public string DatabaseName { get; set; } = "";
    public string Environment { get; set; } = "";
    public DateTime Utc { get; set; }
    public string? By { get; set; }
    public string? HashBefore { get; set; }
    public string? HashAfter { get; set; }
    public string? DefinitionBefore { get; set; }
    public string Outcome { get; set; } = "";
    public string? Error { get; set; }
    public string? Checks { get; set; }
    /// <summary>Copy of the original procedure created in the target database before the change.</summary>
    public string? BackupName { get; set; }
}
