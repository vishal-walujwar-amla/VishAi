using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ReportScheduler.Services.Migration;

public static class ExecModes
{
    public const string Script = "script", Direct = "direct", Hybrid = "hybrid";
    public static bool Valid(string? m) => m is Script or Direct or Hybrid;
}

public static class Strategies
{
    public const string Insert = "insert", Update = "update", Upsert = "upsert";
    public static bool Valid(string? s) => s is Insert or Update or Upsert;
}

public static class IdentityModes
{
    /// <summary>Keep the source id values (SET IDENTITY_INSERT on the destination).</summary>
    public const string Preserve = "preserve";
    /// <summary>The destination generates new ids; rows are matched by a natural key and child tables are re-pointed to the new parent ids.</summary>
    public const string Remap = "remap";
    /// <summary>The table has no identity column that matters.</summary>
    public const string None = "none";
}

public static class Incremental
{
    public const string Full = "full", PkRange = "pk-range", ModifiedDate = "modified-date", RowVersion = "rowversion", ChangeTracking = "change-tracking", Cdc = "cdc", Filter = "filter", Keys = "keys";
    public static readonly string[] All = { Full, PkRange, ModifiedDate, RowVersion, ChangeTracking, Cdc, Filter, Keys };
    public static bool Valid(string? m) => m is not null && All.Contains(m);
}

/// <summary>Where a migration reads from or writes to. Exactly one of <see cref="Ref"/> (a registered server "m:3" or a Server Vault entry "v:7") or <see cref="Connection"/> (a saved migration connection "c:2") is used.</summary>
public sealed class PlanEndpoint
{
    public string? Ref { get; set; }
    public string? Database { get; set; }
}

public sealed class ColumnMap
{
    public string Source { get; set; } = "";
    public string Dest { get; set; } = "";
    /// <summary>null (copy as is), "trim", "upper", "lower", "default:&lt;literal&gt;" (replace NULL) or "constant:&lt;literal&gt;" (always this value).</summary>
    public string? Transform { get; set; }
}

public sealed class TablePlan
{
    public string Table { get; set; } = "";
    public string? DestTable { get; set; }
    public List<ColumnMap> Columns { get; set; } = new();
    public string Strategy { get; set; } = Strategies.Insert;
    /// <summary>The column(s) that identify a row on the source (normally the primary key). Used for batching, resume and matching.</summary>
    public string[] Key { get; set; } = Array.Empty<string>();
    public string Identity { get; set; } = IdentityModes.Preserve;
    /// <summary>With <see cref="IdentityModes.Remap"/>: the business key that identifies a row on both sides.</summary>
    public string[] NaturalKey { get; set; } = Array.Empty<string>();
    public string Mode { get; set; } = Incremental.Full;
    public string? Column { get; set; }
    /// <summary>pk-range: first and last key (inclusive). Other modes: an explicit starting point instead of the saved watermark.</summary>
    public string? From { get; set; }
    public string? To { get; set; }
    /// <summary>A validated read-only predicate on the source table (mode "filter").</summary>
    public string? Filter { get; set; }
    /// <summary>Change tracking only: also delete on the destination what was deleted on the source. Needs an explicit authorisation when the run is approved.</summary>
    public bool ApplyDeletes { get; set; }
    /// <summary>Minutes to re-read before the saved watermark. Batches are idempotent, so overlapping is safe and protects against late commits and clock differences.</summary>
    public int OverlapMinutes { get; set; } = 5;
    /// <summary>Mode "keys": exactly these rows, by their key values in key-column order (as text). Produced by the ETL Studio's entity resolver.</summary>
    public List<string[]> Keys { get; set; } = new();
}

public sealed class PlanOptions
{
    public int BatchSize { get; set; } = 5000;
    public int MinBatchSize { get; set; } = 250;
    public int MaxBatchSize { get; set; } = 50000;
    public bool Adaptive { get; set; } = true;
    public int TargetBatchSeconds { get; set; } = 6;
    public int MaxParallelTables { get; set; } = 2;
    public int CommandTimeoutSeconds { get; set; } = 300;
    public int MaxRetries { get; set; } = 6;
    public int ScriptRowsPerStatement { get; set; } = 500;
    public int ScriptMaxStatementKb { get; set; } = 1024;
    public bool UseWatermarks { get; set; } = true;
    /// <summary>Pause when the destination reports pressure (Azure resource stats, log fullness).</summary>
    public bool WatchDestinationResources { get; set; } = true;
}

public sealed class MigrationPlan
{
    public string Name { get; set; } = "";
    public PlanEndpoint Source { get; set; } = new();
    public PlanEndpoint Destination { get; set; } = new();
    public string Mode { get; set; } = ExecModes.Direct;
    public List<TablePlan> Tables { get; set; } = new();
    public PlanOptions Options { get; set; } = new();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };
    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static MigrationPlan? FromJson(string json) { try { return JsonSerializer.Deserialize<MigrationPlan>(json, Json); } catch (JsonException) { return null; } }

    /// <summary>Everything that decides what is written where. An approval is tied to this hash, so changing the plan after approval invalidates it.</summary>
    public string Hash()
    {
        var copy = FromJson(ToJson())!; copy.Name = "";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(copy.ToJson())))[..24];
    }

    /// <summary>Stable text for one pair of databases, so watermarks follow the pair and not one plan.</summary>
    public string Scope() => (Source.Ref + "/" + Source.Database + ">" + Destination.Ref + "/" + Destination.Database).ToLowerInvariant();
}

/// <summary>One finding of the preflight. "error" blocks the run, "warning" needs a decision, "info" is context.</summary>
public sealed record PreflightItem(string Level, string Table, string Check, string Message);

public sealed class PlanValidation
{
    public static List<string> Validate(MigrationPlan p)
    {
        var e = new List<string>();
        if (string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 100) e.Add("Give the plan a name (100 characters at most).");
        if (string.IsNullOrWhiteSpace(p.Source.Ref) || string.IsNullOrWhiteSpace(p.Source.Database)) e.Add("Choose the source server and database.");
        if (string.IsNullOrWhiteSpace(p.Destination.Ref) || string.IsNullOrWhiteSpace(p.Destination.Database)) e.Add("Choose the destination server and database.");
        if (p.Source.Ref == p.Destination.Ref && string.Equals(p.Source.Database, p.Destination.Database, StringComparison.OrdinalIgnoreCase)) e.Add("The source and the destination are the same database.");
        if (!ExecModes.Valid(p.Mode)) e.Add("Choose an execution mode.");
        if (p.Tables.Count == 0) e.Add("Select at least one table.");
        if (p.Tables.Count > 400) e.Add("A plan can hold 400 tables at most.");
        var o = p.Options;
        if (o.BatchSize < 1 || o.BatchSize > 500_000) e.Add("Batch size must be between 1 and 500,000.");
        if (o.MinBatchSize < 1 || o.MinBatchSize > o.BatchSize) e.Add("The smallest batch must be at least 1 and not above the batch size.");
        if (o.MaxBatchSize < o.BatchSize || o.MaxBatchSize > 1_000_000) e.Add("The largest batch must not be below the batch size.");
        if (o.MaxParallelTables is < 1 or > 16) e.Add("Parallel tables must be between 1 and 16.");
        if (o.CommandTimeoutSeconds is < 5 or > 86_400) e.Add("The command timeout must be between 5 seconds and 24 hours.");
        if (o.MaxRetries is < 0 or > 30) e.Add("Retries must be between 0 and 30.");
        if (o.ScriptRowsPerStatement is < 1 or > 1000) e.Add("Rows per INSERT statement must be between 1 and 1,000 (SQL Server limit).");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in p.Tables)
        {
            var name = t.Table?.Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 260) { e.Add("A table has no name."); continue; }
            if (!seen.Add(name)) e.Add($"{name} is listed twice.");
            if (!Strategies.Valid(t.Strategy)) e.Add($"{name}: choose insert, update or upsert.");
            if (!Incremental.Valid(t.Mode)) e.Add($"{name}: unknown selection mode '{t.Mode}'.");
            if (t.Identity is not (IdentityModes.Preserve or IdentityModes.Remap or IdentityModes.None)) e.Add($"{name}: unknown identity mode.");
            if (t.Identity == IdentityModes.Remap && t.NaturalKey.Length == 0) e.Add($"{name}: remapping ids needs a natural key (the business key that identifies a row on both sides).");
            if (t.Mode is Incremental.ModifiedDate or Incremental.RowVersion && string.IsNullOrWhiteSpace(t.Column)) e.Add($"{name}: name the column that holds the change date or row version.");
            if (t.Mode == Incremental.Filter && string.IsNullOrWhiteSpace(t.Filter)) e.Add($"{name}: write the filter.");
            if (t.ApplyDeletes && t.Mode != Incremental.ChangeTracking) e.Add($"{name}: deletes can only be carried over with Change Tracking (other methods cannot see deleted rows).");
            if (t.Mode == Incremental.Keys && t.Keys.Count == 0) e.Add($"{name}: no rows were selected.");
            if (t.Mode == Incremental.Keys && t.Keys.Count > 2_000_000) e.Add($"{name}: more than 2,000,000 selected rows; migrate the whole table instead.");
            if (t.Mode == Incremental.Keys && t.Keys.Select(k => k.Length).Distinct().Count() > 1) e.Add($"{name}: the selected keys do not all have the same number of parts.");
            if (t.OverlapMinutes is < 0 or > 10_080) e.Add($"{name}: overlap must be between 0 and 10,080 minutes.");
            if (t.Key.Concat(t.NaturalKey).Concat(t.Columns.SelectMany(c => new[] { c.Source, c.Dest })).Any(c => string.IsNullOrWhiteSpace(c) || c.Length > 128)) e.Add($"{name}: a column name is empty or too long.");
        }
        return e;
    }
}
