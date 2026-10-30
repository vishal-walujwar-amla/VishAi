namespace ReportScheduler.Services.Monitoring.Audit;

/// <summary>What to look for. Times are the SERVER's local clock (the transaction log and most DMVs use it).</summary>
public sealed class AuditOptions
{
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    /// <summary>SQL LIKE pattern on schema.table (for example <c>dbo.Znode%</c>). Empty = all tables.</summary>
    public string? TableLike { get; set; }
    /// <summary>SQL LIKE pattern on the login name. Empty = everyone.</summary>
    public string? UserLike { get; set; }
    public bool IncludeInserts { get; set; }
    public bool IncludeUpdates { get; set; } = true;
    /// <summary>Show the column values of deleted rows (they are stored encrypted with the report).</summary>
    public bool DecodeValues { get; set; } = true;
    public bool SchemaChanges { get; set; } = true;
    public bool Statements { get; set; } = true;
    /// <summary>Znode-style CreatedBy/ModifiedBy + CreatedDate/ModifiedDate activity (reads application tables, so it is opt-in).</summary>
    public bool RowActivity { get; set; }
    /// <summary>Optional: a SQL Server Audit file pattern or an Azure SQL Auditing blob URL, read with sys.fn_get_audit_file.</summary>
    public string? AuditFilePath { get; set; }
}

public sealed class LogCoverage
{
    public DateTime? Earliest { get; set; }
    public DateTime? Latest { get; set; }
    public string? RecoveryModel { get; set; }
    public string? LogReuseWait { get; set; }
    public double? LogUsedMb { get; set; }
    public DateTime ServerNow { get; set; }
    public string? ServerOffset { get; set; }
}

public sealed class AuditOp
{
    public string Table { get; set; } = "";
    /// <summary>DELETE | INSERT | UPDATE</summary>
    public string Operation { get; set; } = "";
    public int Rows { get; set; }
}

public sealed class AuditTransaction
{
    public string Id { get; set; } = "";
    public string User { get; set; } = "";
    public DateTime Begin { get; set; }
    public DateTime? End { get; set; }
    /// <summary>Committed | RolledBack | InProgress</summary>
    public string Status { get; set; } = "";
    public string Name { get; set; } = "";
    public List<AuditOp> Ops { get; set; } = new();
}

public sealed class DeletedRow
{
    public string TransactionId { get; set; } = "";
    public string User { get; set; } = "";
    public DateTime Time { get; set; }
    public string Table { get; set; } = "";
    public List<DecodedValue> Values { get; set; } = new();
    public string? Note { get; set; }
    public string? Raw { get; set; }
}

/// <summary>The consolidated "who changed what" line: one per user, table and operation.</summary>
public sealed class ChangeSummaryLine
{
    public string User { get; set; } = "";
    public string Table { get; set; } = "";
    public string Operation { get; set; } = "";
    public long Rows { get; set; }
    public int Transactions { get; set; }
    public DateTime First { get; set; }
    public DateTime Last { get; set; }
}

public sealed class SchemaChange
{
    public string Source { get; set; } = "";       // Object dates | Default trace | Log
    public DateTime Time { get; set; }
    public string? User { get; set; }
    public string? Host { get; set; }
    public string? Application { get; set; }
    public string Event { get; set; } = "";
    public string? ObjectType { get; set; }
    public string? ObjectName { get; set; }
    public string? Detail { get; set; }
}

public sealed class StatementRow
{
    public string Source { get; set; } = "";       // Query Store | Audit file
    public DateTime? First { get; set; }
    public DateTime? Last { get; set; }
    public string Kind { get; set; } = "";         // DELETE | UPDATE | INSERT | MERGE | TRUNCATE | DROP | ALTER | CREATE
    public long? Executions { get; set; }
    public long? Rows { get; set; }
    public string? User { get; set; }
    public string? Host { get; set; }
    public string? Application { get; set; }
    public string? Table { get; set; }
    public bool? Succeeded { get; set; }
    public string Text { get; set; } = "";
}

public sealed class RowActivityLine
{
    public string Table { get; set; } = "";
    public string Kind { get; set; } = "";          // Created | Modified
    public string? ById { get; set; }
    public string? ByName { get; set; }
    public long Rows { get; set; }
    public DateTime? First { get; set; }
    public DateTime? Last { get; set; }
}

public sealed class AuditSection<T>
{
    public bool Available { get; set; }
    /// <summary>Why a section is empty or unavailable (permission, platform, not enabled...).</summary>
    public string? Message { get; set; }
    public List<T> Rows { get; set; } = new();
}

public sealed class ChangeAuditReport
{
    public string Server { get; set; } = "";
    public string Database { get; set; } = "";
    public string Platform { get; set; } = "";
    public DateTime GeneratedUtc { get; set; } = DateTime.UtcNow;
    public AuditOptions Options { get; set; } = new();
    public LogCoverage? Coverage { get; set; }

    public bool LogAvailable { get; set; }
    public string? LogMessage { get; set; }
    public long DeletedRowCount { get; set; }
    public long InsertedRowCount { get; set; }
    public long UpdatedRowCount { get; set; }
    public int TransactionCount { get; set; }
    public int RolledBackTransactions { get; set; }
    public bool DeletedRowsTruncated { get; set; }
    public bool TransactionsTruncated { get; set; }

    public List<ChangeSummaryLine> Summary { get; set; } = new();
    public List<AuditTransaction> Transactions { get; set; } = new();
    public List<DeletedRow> DeletedRows { get; set; } = new();

    public AuditSection<SchemaChange> Schema { get; set; } = new();
    public AuditSection<StatementRow> Statements { get; set; } = new();
    public AuditSection<StatementRow> AuditFile { get; set; } = new();
    public AuditSection<RowActivityLine> RowActivity { get; set; } = new();
    public List<string> Notes { get; set; } = new();

    public string Headline() =>
        LogAvailable
            ? $"{DeletedRowCount:N0} row(s) deleted, {UpdatedRowCount:N0} updated, {InsertedRowCount:N0} inserted by {Summary.Select(s => s.User).Distinct().Count()} user(s) in {Summary.Select(s => s.Table).Distinct().Count()} table(s)"
            : "Transaction log not readable on this server: see the other sources";
}
