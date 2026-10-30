<#
  Sample workload for the SQL Profiler: procedure calls (RPC and EXEC), a nested call, a failure, a client timeout,
  entity calls through parameterised SQL (mapped) and through instrumentation tags, and unrelated SQL that must NOT be captured.

  Usage (start a capture first, selecting the dbo.usp_* procedures and, for entity calls, the mapping
  "Order.ByCustomer  text  FROM dbo.Orders o WHERE o.CustomerId = @c" plus "Capture calls the application tags itself"):
    powershell -File sql/profiler/samples/sample-workload.ps1 -ConnectionString "Server=...;Database=ProfDemo;Integrated Security=true;TrustServerCertificate=true"
  The connection string is used only for this run and never stored.
#>
param([Parameter(Mandatory)] [string] $ConnectionString, [int] $Repeat = 3)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Data
$cs = $ConnectionString.TrimEnd(';') + ';Application Name=ShopApp;'

function Invoke-Proc([string]$name, [hashtable]$params, [int]$timeout = 30) {
    $c = New-Object System.Data.SqlClient.SqlConnection $cs; $c.Open()
    try {
        $cmd = $c.CreateCommand(); $cmd.CommandText = $name; $cmd.CommandType = 'StoredProcedure'; $cmd.CommandTimeout = $timeout
        foreach ($k in $params.Keys) { [void]$cmd.Parameters.AddWithValue($k, $params[$k]) }
        $r = $cmd.ExecuteReader(); while ($r.Read() -or $r.NextResult()) { }; $r.Close()
    } catch { Write-Host "  (expected) $name -> $($_.Exception.Message)" } finally { $c.Close() }
}
function Invoke-Sql([string]$sql, [hashtable]$params) {
    $c = New-Object System.Data.SqlClient.SqlConnection $cs; $c.Open()
    try { $cmd = $c.CreateCommand(); $cmd.CommandText = $sql; foreach ($k in $params.Keys) { [void]$cmd.Parameters.AddWithValue($k, $params[$k]) }; $r = $cmd.ExecuteReader(); while ($r.Read()) { }; $r.Close() } finally { $c.Close() }
}

for ($i = 1; $i -le $Repeat; $i++) {
    Write-Host "Round $i"
    Invoke-Proc 'dbo.usp_OrdersByYear' @{ '@Year' = 2024 }
    Invoke-Proc 'dbo.usp_CustomerByCode' @{ '@Code' = 'C7' }
    Invoke-Proc 'dbo.usp_SearchOrders' @{ '@CustomerId' = 5 }
    Invoke-Proc 'dbo.usp_SearchOrders' @{ }
    Invoke-Proc 'dbo.usp_CustomerSummary' @{ '@CustomerId' = 9 }            # nested: one invocation
    Invoke-Proc 'dbo.usp_GetOrder' @{ '@OrderId' = -1 }                     # fails
    # entity SQL: mapped by text anchor, and tagged by instrumentation with a correlation id (N+1 pattern: 6 calls in one request)
    Invoke-Sql 'SELECT o.OrderId FROM dbo.Orders o WHERE o.CustomerId = @c' @{ '@c' = 3 }
    $corr = 'req-' + [guid]::NewGuid().ToString('N').Substring(0, 8)
    1..6 | ForEach-Object { Invoke-Sql "/*vishai:entity=Order;op=Load;corr=$corr*/ SELECT Total FROM dbo.Orders WHERE OrderId = @id" @{ '@id' = $_ } }
    # unrelated: never captured
    Invoke-Sql 'SELECT COUNT(*) FROM dbo.Orders WHERE Total > @t' @{ '@t' = 100 }
}
Invoke-Proc 'dbo.usp_SlowReport' @{ } 1                                  # client timeout after 1 s: shows as Cancelled (attention)
Write-Host 'Done.'
