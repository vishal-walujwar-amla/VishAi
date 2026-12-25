using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Dac;

namespace ReportScheduler.Services;

/// <summary>The SQL Server-facing steps of a backup. Behind an interface so the job's orchestration can be tested without a SQL Server.</summary>
public interface ISqlBackupRunner
{
    /// <summary>Refresh the SAS credential and run BACKUP DATABASE … TO URL … WITH COPY_ONLY.</summary>
    Task BackupToUrlAsync(SqlConnectionStringBuilder server, string database, string credentialName, string sasSecret,
        string blobUrl, TimeSpan timeout, CancellationToken ct);

    /// <summary>Import a .bacpac file into a new database on the server.</summary>
    Task ImportBacpacAsync(SqlConnectionStringBuilder server, string bacpacPath, string database, TimeSpan timeout, CancellationToken ct, Action<string>? progress = null);

    /// <summary>Export a database to a local .bacpac file by connecting to it directly (no Azure management API).</summary>
    Task ExportBacpacAsync(SqlConnectionStringBuilder server, string database, string filePath, TimeSpan timeout, CancellationToken ct, Action<string>? progress = null);

    /// <summary>Drop a database if it exists (kicking out any sessions).</summary>
    Task DropDatabaseAsync(SqlConnectionStringBuilder server, string database, CancellationToken ct);
}

public sealed class SqlBackupRunner : ISqlBackupRunner
{
    public async Task BackupToUrlAsync(SqlConnectionStringBuilder server, string database, string credentialName, string sasSecret,
        string blobUrl, TimeSpan timeout, CancellationToken ct)
    {
        var b = new SqlConnectionStringBuilder(server.ConnectionString) { ApplicationName = "VishAi Backup", ConnectTimeout = Math.Max(server.ConnectTimeout, 30) };
        await using var conn = new SqlConnection(b.ConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(BackupJob.BuildBackupSql(credentialName, sasSecret, database, blobUrl), conn)
        { CommandTimeout = (int)Math.Min(int.MaxValue, timeout.TotalSeconds) };
        try { await cmd.ExecuteNonQueryAsync(ct); }
        catch (SqlException ex)
        {
            throw new InvalidOperationException(
                "BACKUP DATABASE ... TO URL failed. This needs Azure SQL Managed Instance or SQL Server (not Azure SQL Database), and a login that can " +
                "create credentials and back up the database. Server said: " + ex.Message, ex);
        }
    }

    public async Task ImportBacpacAsync(SqlConnectionStringBuilder server, string bacpacPath, string database, TimeSpan timeout, CancellationToken ct, Action<string>? progress = null)
    {
        var connStr = new SqlConnectionStringBuilder(server.ConnectionString) { ApplicationName = "VishAi Backup", InitialCatalog = "master" }.ConnectionString;
        try
        {
            await RunDacAsync(() =>
            {
                var dac = Hook(new DacServices(connStr), progress);
                using var package = BacPackage.Load(bacpacPath);
                dac.ImportBacpac(package, database);
            }, timeout, ct, "Importing the BACPAC into the staging server");
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or TimeoutException))
        {
            throw new InvalidOperationException(
                "Importing the BACPAC into the staging SQL Server failed. The staging login needs permission to create databases, and the server " +
                "needs enough free disk space. " + ex.GetBaseException().Message, ex);
        }
    }

    public async Task ExportBacpacAsync(SqlConnectionStringBuilder server, string database, string filePath, TimeSpan timeout, CancellationToken ct, Action<string>? progress = null)
    {
        // Connect to the database itself so no access to master is needed (Azure SQL Database logins often have none).
        var connStr = new SqlConnectionStringBuilder(server.ConnectionString) { ApplicationName = "VishAi Backup", InitialCatalog = database, ConnectTimeout = Math.Max(server.ConnectTimeout, 30) }.ConnectionString;
        try
        {
            await RunDacAsync(() => Hook(new DacServices(connStr), progress).ExportBacpac(filePath, database), timeout, ct, "Exporting the BACPAC");
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or TimeoutException))
        {
            throw new InvalidOperationException(
                "Exporting the BACPAC directly from the database failed. Check that the SQL login can read the whole database, that the Azure SQL firewall " +
                "allows this app host's IP address, and that there is free disk space for the file. " + ex.GetBaseException().Message, ex);
        }
    }

    private static DacServices Hook(DacServices dac, Action<string>? progress)
    {
        if (progress is not null)
        {
            dac.ProgressChanged += (_, e) => progress(e.Message);
            dac.Message += (_, e) => progress(e.Message.Message);
        }
        return dac;
    }

    /// <summary>DacFx is synchronous: run it on a worker thread and stop waiting when the timeout or cancellation fires.</summary>
    private static async Task RunDacAsync(Action work, TimeSpan timeout, CancellationToken ct, string what)
    {
        var task = Task.Run(work, CancellationToken.None);
        var finished = await Task.WhenAny(task, Task.Delay(timeout, ct));
        if (finished != task)
        {
            _ = task.ContinueWith(_ => { }, TaskScheduler.Default);     // observe a late failure
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"{what} did not finish within {timeout.TotalMinutes:0} minutes.");
        }
        await task;
    }
    public async Task DropDatabaseAsync(SqlConnectionStringBuilder server, string database, CancellationToken ct)
    {
        var b = new SqlConnectionStringBuilder(server.ConnectionString) { ApplicationName = "VishAi Backup", InitialCatalog = "master", ConnectTimeout = 30 };
        await using var conn = new SqlConnection(b.ConnectionString);
        await conn.OpenAsync(ct);
        var q = database.Replace("]", "]]");
        await using var cmd = new SqlCommand(
            $"IF DB_ID(@n) IS NOT NULL BEGIN ALTER DATABASE [{q}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{q}]; END", conn)
        { CommandTimeout = 300 };
        cmd.Parameters.AddWithValue("@n", database);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Checks that a connection string points at a SQL Server that can act as a staging server. Returns a short summary or throws with the reason.</summary>
    public static async Task<string> CheckStagingAsync(string connectionString, CancellationToken ct)
    {
        var b = new SqlConnectionStringBuilder(connectionString) { ApplicationName = "VishAi Backup", InitialCatalog = "master", ConnectTimeout = 15 };
        await using var conn = new SqlConnection(b.ConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            "SELECT CAST(SERVERPROPERTY('EngineEdition') AS int), CAST(SERVERPROPERTY('Edition') AS nvarchar(100)), CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(50)), " +
            "ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'CREATE ANY DATABASE'), 0), ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY CREDENTIAL'), 0)", conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        var engine = r.GetInt32(0); var edition = r.GetString(1); var version = r.GetString(2);
        var canCreate = r.GetInt32(3) == 1; var canCredential = r.GetInt32(4) == 1;

        if (engine == 5)
            throw new InvalidOperationException("That is an Azure SQL Database, which cannot create .bak files. The staging server must be SQL Server (any edition), a SQL Server VM / container, or an Azure SQL Managed Instance.");
        if (engine == 6)
            throw new InvalidOperationException("Azure Synapse can't be used as a staging server.");
        var missing = new List<string>();
        if (!canCreate) missing.Add("CREATE ANY DATABASE");
        if (!canCredential) missing.Add("ALTER ANY CREDENTIAL");
        if (missing.Count > 0)
            throw new InvalidOperationException($"Connected to {edition} {version}, but the login lacks: {string.Join(", ", missing)}.");
        return $"Connected to {edition} {version}. The login can create databases and credentials.";
    }
}

