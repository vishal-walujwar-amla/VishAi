using System.Data;
using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ReportScheduler.Services.Profiler;

/// <summary>
/// Instrumentation for applications that want their entity calls identified by the SQL Profiler. Copy this file into the application (it depends
/// only on ADO.NET and, for the interceptor, EF Core). Inside <c>using (EntityTag.Begin("Order", "Load", requestId))</c> every command is tagged:
/// <list type="bullet">
/// <item>text commands get a leading comment <c>/*vishai:entity=Order;op=Load;corr=…*/</c> (EF Core, Dapper, plain ADO.NET);</item>
/// <item>stored-procedure commands cannot carry a comment, so CONTEXT_INFO is set on the same connection first (one extra round trip).</item>
/// </list>
/// The tag holds names and a correlation id only, never data. The profiler captures tagged SQL only when "instrumentation" is switched on for a capture.
/// </summary>
public static partial class EntityTag
{
    private static readonly AsyncLocal<Scope?> Current = new();
    [GeneratedRegex(@"[^A-Za-z0-9_.\-:]")] private static partial Regex Unsafe();

    public sealed record Scope(string Entity, string Operation, string? Correlation, Scope? Parent) : IDisposable
    {
        public void Dispose() => Current.Value = Parent;
    }

    public static Scope Begin(string entity, string operation, string? correlation = null)
    {
        var s = new Scope(Clean(entity, 100), Clean(operation, 100), correlation is null ? System.Diagnostics.Activity.Current?.TraceId.ToString() : Clean(correlation, 100), Current.Value);
        Current.Value = s;
        return s;
    }

    public static Scope? Active => Current.Value;

    private static string Clean(string v, int max) { var s = Unsafe().Replace(v ?? "", ""); return s.Length > max ? s[..max] : s; }

    public static string? Text(Scope? s = null)
    {
        s ??= Current.Value; if (s is null || s.Entity.Length == 0 || s.Operation.Length == 0) return null;
        // the corr value of the tag may not contain ':' in the profiler's parser beyond its allowed set; Clean keeps [A-Za-z0-9_.-:]
        return $"vishai:entity={s.Entity.Replace(":", "")};op={s.Operation.Replace(":", "")}" + (string.IsNullOrEmpty(s.Correlation) ? "" : ";corr=" + s.Correlation);
    }

    /// <summary>Tags one command with the active scope (no-op outside a scope). Safe to call more than once.</summary>
    public static void Apply(DbCommand cmd)
    {
        var tag = Text(); if (tag is null) return;
        if (cmd.CommandType == CommandType.Text)
        {
            if (!cmd.CommandText.StartsWith("/*vishai:", StringComparison.Ordinal)) cmd.CommandText = "/*" + tag + "*/ " + cmd.CommandText;
            return;
        }
        if (cmd.CommandType == CommandType.StoredProcedure && cmd.Connection is { State: ConnectionState.Open } conn)
        {
            using var set = conn.CreateCommand();
            set.Transaction = cmd.Transaction;
            var bytes = Encoding.ASCII.GetBytes(tag.Length > 128 ? tag[..128] : tag);   // CONTEXT_INFO holds 128 bytes
            set.CommandText = "SET CONTEXT_INFO 0x" + Convert.ToHexString(bytes);
            set.ExecuteNonQuery();
        }
    }
}

/// <summary>EF Core interceptor that applies <see cref="EntityTag"/> to every command: <c>options.AddInterceptors(new EntityTagCommandInterceptor())</c>.</summary>
public sealed class EntityTagCommandInterceptor : DbCommandInterceptor
{
    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) { EntityTag.Apply(command); return result; }
    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result) { EntityTag.Apply(command); return result; }
    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result) { EntityTag.Apply(command); return result; }
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) { EntityTag.Apply(command); return ValueTask.FromResult(result); }
    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default) { EntityTag.Apply(command); return ValueTask.FromResult(result); }
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) { EntityTag.Apply(command); return ValueTask.FromResult(result); }
}
