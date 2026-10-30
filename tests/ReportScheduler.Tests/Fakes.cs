using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ReportScheduler.Tests;

/// <summary>
/// In-process stand-ins for Azure: Entra token endpoint, Azure Resource Manager (SQL export + async operation polling)
/// and Blob Storage. The "export" writes a blob, exactly like the real service does.
/// </summary>
public sealed class FakeAzure : IDisposable
{
    private readonly HttpListener _http = new();
    private readonly CancellationTokenSource _cts = new();
    public ConcurrentDictionary<string, byte[]> Blobs { get; } = new();
    public ConcurrentBag<string> ExportBodies { get; } = new();
    public ConcurrentBag<string> ExportUrls { get; } = new();
    public ConcurrentBag<string?> AuthHeaders { get; } = new();
    public string Container { get; set; } = "db-backups";

    /// <summary>How many polls report InProgress before the final state.</summary>
    public int InProgressPolls { get; set; } = 1;
    /// <summary>Succeeded | Failed | RejectExport</summary>
    public string Outcome { get; set; } = "Succeeded";
    public byte[] ExportContent { get; set; } = Encoding.UTF8.GetBytes(new string('x', 4096));

    private int _polls;
    private string? _pendingBlob;

    public string Root { get; }
    public string BlobEndpoint => $"{Root}/devstore";
    public string StorageConnection =>
        $"DefaultEndpointsProtocol=http;AccountName=devstore;AccountKey={Convert.ToBase64String(Encoding.UTF8.GetBytes("fake-key-for-tests-0123456789"))};BlobEndpoint={BlobEndpoint};";

    public FakeAzure()
    {
        // A free port can be taken by another process between choosing it and listening on it: try a new one a few times.
        for (var attempt = 1; ; attempt++)
        {
            Root = $"http://127.0.0.1:{FreePort()}";
            _http.Prefixes.Clear();
            _http.Prefixes.Add(Root + "/");
            try { _http.Start(); break; }
            catch (HttpListenerException) when (attempt < 5) { }
        }
        _ = Task.Run(LoopAsync);
    }

    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p;
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _http.GetContextAsync(); } catch { return; }
            try { Handle(ctx); } catch { try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { } }
        }
    }

    private void Handle(HttpListenerContext ctx)
    {
        var req = ctx.Request; var res = ctx.Response;
        var path = req.Url!.AbsolutePath;
        var q = req.QueryString;

        // ---- Entra token ----
        if (path.EndsWith("/oauth2/v2.0/token") && req.HttpMethod == "POST")
        {
            Json(res, 200, "{\"access_token\":\"tok-123\",\"expires_in\":3600}"); return;
        }

        // ---- ARM: start export ----
        if (path.Contains("/providers/Microsoft.Sql/servers/") && path.EndsWith("/export") && req.HttpMethod == "POST")
        {
            AuthHeaders.Add(req.Headers["Authorization"]);
            ExportUrls.Add(req.Url.PathAndQuery);
            var body = new StreamReader(req.InputStream).ReadToEnd();
            ExportBodies.Add(body);
            if (Outcome == "RejectExport") { Json(res, 403, "{\"error\":{\"code\":\"AuthorizationFailed\",\"message\":\"nope\"}}"); return; }
            using var doc = JsonDocument.Parse(body);
            var uri = new Uri(doc.RootElement.GetProperty("storageUri").GetString()!);
            _pendingBlob = uri.AbsolutePath.Substring("/devstore/".Length);   // "container/blob/path"
            _polls = 0;
            res.StatusCode = 202;
            res.Headers["Azure-AsyncOperation"] = $"{Root}/operations/op1";
            res.Close();
            return;
        }

        // ---- ARM: poll ----
        if (path == "/operations/op1")
        {
            _polls++;
            if (_polls <= InProgressPolls) { Json(res, 200, "{\"status\":\"InProgress\"}"); return; }
            if (Outcome == "Failed") { Json(res, 200, "{\"status\":\"Failed\",\"error\":{\"message\":\"Export blew up\"}}"); return; }
            Blobs[_pendingBlob!] = ExportContent;
            Json(res, 200, "{\"status\":\"Succeeded\"}"); return;
        }

        // ---- Blob storage: /devstore/{container}[/{blob}] ----
        if (path.StartsWith("/devstore/"))
        {
            var rest = path.Substring("/devstore/".Length).TrimEnd('/');
            var isContainerOp = q["restype"] == "container";
            if (isContainerOp && req.HttpMethod == "PUT")
            {
                res.StatusCode = 201; res.Headers["ETag"] = "\"0x1\""; res.Headers["Last-Modified"] = DateTime.UtcNow.ToString("R"); res.Close(); return;
            }
            if (isContainerOp && q["comp"] == "list")
            {
                var items = string.Concat(Blobs.Keys.Where(k => k.StartsWith(rest + "/")).Select(k =>
                    $"<Blob><Name>{k.Substring(rest.Length + 1)}</Name><Properties><Content-Length>{Blobs[k].Length}</Content-Length></Properties></Blob>"));
                var xml = $"<?xml version=\"1.0\" encoding=\"utf-8\"?><EnumerationResults ServiceEndpoint=\"{BlobEndpoint}/\" ContainerName=\"{rest}\"><Blobs>{items}</Blobs><NextMarker /></EnumerationResults>";
                Bytes(res, 200, Encoding.UTF8.GetBytes(xml), "application/xml"); return;
            }
            if (!isContainerOp && req.HttpMethod == "PUT" && q["comp"] is null)
            {
                using var ms = new MemoryStream(); req.InputStream.CopyTo(ms);
                Blobs[rest] = ms.ToArray();
                res.StatusCode = 201; res.Headers["ETag"] = "\"0x3\""; res.Headers["Last-Modified"] = DateTime.UtcNow.ToString("R");
                res.Headers["x-ms-request-server-encrypted"] = "true"; res.Close(); return;
            }
            if (!isContainerOp && req.HttpMethod == "DELETE")
            {
                var existed = Blobs.TryRemove(rest, out _);
                res.StatusCode = existed ? 202 : 404; if (!existed) res.Headers["x-ms-error-code"] = "BlobNotFound"; res.Close(); return;
            }
            if (!isContainerOp && (req.HttpMethod == "HEAD" || req.HttpMethod == "GET"))
            {
                if (!Blobs.TryGetValue(rest, out var data))
                {
                    res.StatusCode = 404; res.Headers["x-ms-error-code"] = "BlobNotFound"; res.Close(); return;
                }
                res.StatusCode = 200;
                res.Headers["ETag"] = "\"0x2\""; res.Headers["Last-Modified"] = DateTime.UtcNow.ToString("R");
                res.Headers["x-ms-blob-type"] = "BlockBlob";
                res.ContentType = "application/octet-stream";
                res.ContentLength64 = data.Length;
                var range = req.Headers["x-ms-range"] ?? req.Headers["Range"];
                if (req.HttpMethod == "GET" && range is not null && System.Text.RegularExpressions.Regex.Match(range, @"bytes=(\d+)-(\d*)") is { Success: true } m)
                {
                    var start = long.Parse(m.Groups[1].Value);
                    var end = m.Groups[2].Value.Length > 0 ? Math.Min(long.Parse(m.Groups[2].Value), data.Length - 1) : data.Length - 1;
                    var slice = data.AsSpan((int)start, (int)(end - start + 1));
                    res.StatusCode = 206; res.Headers["Content-Range"] = $"bytes {start}-{end}/{data.Length}"; res.ContentLength64 = slice.Length;
                    res.OutputStream.Write(slice); res.Close(); return;
                }
                if (req.HttpMethod == "GET") res.OutputStream.Write(data);
                res.Close(); return;
            }
        }

        res.StatusCode = 404; res.Close();
    }

    private static void Json(HttpListenerResponse res, int code, string body) => Bytes(res, code, Encoding.UTF8.GetBytes(body), "application/json");
    private static void Bytes(HttpListenerResponse res, int code, byte[] body, string type)
    {
        res.StatusCode = code; res.ContentType = type; res.ContentLength64 = body.Length;
        res.OutputStream.Write(body); res.Close();
    }

    public void Dispose() { _cts.Cancel(); try { _http.Close(); } catch { } }
}

/// <summary>Minimal SMTP sink: accepts any message (no TLS / auth) and keeps the raw DATA for assertions.</summary>
public sealed class FakeSmtp : IDisposable
{
    private readonly TcpListener _l;
    public int Port { get; }
    public ConcurrentQueue<(string From, List<string> To, string Data)> Messages { get; } = new();

    public FakeSmtp()
    {
        _l = new TcpListener(IPAddress.Loopback, 0); _l.Start();
        Port = ((IPEndPoint)_l.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await _l.AcceptTcpClientAsync(); } catch { return; }
                _ = Task.Run(() => Session(c));
            }
        });
    }

    private void Session(TcpClient c)
    {
        using var _ = c;
        using var s = c.GetStream();
        var r = new StreamReader(s, Encoding.ASCII); var w = new StreamWriter(s, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
        string from = ""; var to = new List<string>();
        w.WriteLine("220 fake ESMTP");
        string? line;
        while ((line = r.ReadLine()) is not null)
        {
            var u = line.ToUpperInvariant();
            if (u.StartsWith("EHLO") || u.StartsWith("HELO")) { w.WriteLine("250-fake"); w.WriteLine("250 SIZE 52428800"); }
            else if (u.StartsWith("MAIL FROM")) { from = line; w.WriteLine("250 OK"); }
            else if (u.StartsWith("RCPT TO")) { to.Add(line); w.WriteLine("250 OK"); }
            else if (u == "DATA")
            {
                w.WriteLine("354 go");
                var sb = new StringBuilder();
                while ((line = r.ReadLine()) is not null && line != ".") sb.AppendLine(line.StartsWith("..") ? line[1..] : line);
                Messages.Enqueue((from, new List<string>(to), sb.ToString()));
                w.WriteLine("250 queued");
            }
            else if (u == "QUIT") { w.WriteLine("221 bye"); return; }
            else if (u == "RSET") { to.Clear(); w.WriteLine("250 OK"); }
            else w.WriteLine("250 OK");
        }
    }

    public void Dispose() => _l.Stop();
}


/// <summary>Stand-in for the SQL Server steps. Records what the job asked for and simulates the results (a .bak lands in the fake blob store).</summary>
public sealed class FakeSqlRunner : ReportScheduler.Services.ISqlBackupRunner
{
    private readonly FakeAzure _azure;
    public FakeSqlRunner(FakeAzure azure) { _azure = azure; }

    public List<string> Calls { get; } = new();
    public List<(string Server, string Database, string Credential, string Secret, string Url)> Backups { get; } = new();
    public string? ImportedPath { get; private set; }
    public long ImportedBytes { get; private set; }
    public bool FailImport { get; set; }
    public bool FailExport { get; set; }
    public string? ExportedPath { get; private set; }
    public long ExportBytes { get; set; } = 4096;
    public Func<string, string?, Task>? OnExport { get; set; }
    public bool FailBackup { get; set; }

    public Task BackupToUrlAsync(Microsoft.Data.SqlClient.SqlConnectionStringBuilder server, string database, string credentialName, string sasSecret,
        string blobUrl, TimeSpan timeout, CancellationToken ct)
    {
        Calls.Add("backup:" + database);
        Backups.Add((server.DataSource, database, credentialName, sasSecret, blobUrl));
        if (FailBackup) throw new InvalidOperationException("backup boom");
        _azure.Blobs[new Uri(blobUrl).AbsolutePath.Substring("/devstore/".Length)] = System.Text.Encoding.ASCII.GetBytes(new string('B', 8192));
        return Task.CompletedTask;
    }

    public async Task ExportBacpacAsync(Microsoft.Data.SqlClient.SqlConnectionStringBuilder server, string database, string filePath, TimeSpan timeout, CancellationToken ct, Action<string>? progress = null)
    {
        Calls.Add("export:" + database);
        ExportedPath = filePath;
        progress?.Invoke("Extracting schema");
        await Task.Delay(300, ct);                      // long enough for the job to publish a progress phase
        progress?.Invoke("Extracting data");
        if (FailExport) throw new InvalidOperationException("export boom");
        await File.WriteAllBytesAsync(filePath, new byte[ExportBytes], ct);
    }

    public Task ImportBacpacAsync(Microsoft.Data.SqlClient.SqlConnectionStringBuilder server, string bacpacPath, string database, TimeSpan timeout, CancellationToken ct, Action<string>? progress = null)
    {
        Calls.Add("import:" + database);
        ImportedPath = bacpacPath;
        ImportedBytes = new FileInfo(bacpacPath).Length;     // proves the BACPAC was really downloaded to disk first
        if (FailImport) throw new InvalidOperationException("import boom");
        return Task.CompletedTask;
    }

    public Task DropDatabaseAsync(Microsoft.Data.SqlClient.SqlConnectionStringBuilder server, string database, CancellationToken ct)
    {
        Calls.Add("drop:" + database);
        return Task.CompletedTask;
    }
}

