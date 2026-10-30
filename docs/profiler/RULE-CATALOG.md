# SP Diagnostics rule catalog

Engine `spdiag-1.0`. Generated from `Services/Profiler/SpRules.cs` (`VISHAI_WRITE_DOCS=1 dotnet test --filter ProfilerDocsTests`). Deterministic rules only: no AI, no network.

Fix: **auto** = an AST-based candidate is generated when the rule's preconditions hold (otherwise the finding is marked Manual Fix Required); **manual** = a developer writes the candidate; **none** = information only.

| Rule | Version | Category | Title | Detects | Evidence | Fix |
|---|---|---|---|---|---|---|
| SPD001 | 1 | Contract | SET NOCOUNT ON missing | The body never sets NOCOUNT ON, so every statement sends a row-count message to the client. | definition | auto |
| SPD002 | 1 | Sargability | Function on a column in a predicate | A column wrapped in a function or expression in WHERE/ON (YEAR(col) = @y, ISNULL(col, ..) = .., col + 1 = ..). Index seeks on that column are not possible. | definition | auto |
| SPD003 | 1 | Sargability | Leading wildcard LIKE | LIKE pattern that starts with % (literal or '%' + @p). | definition | manual |
| SPD004 | 1 | Types | Implicit conversion on a column | A column compared with a parameter/variable of a higher-precedence type (varchar column = nvarchar parameter, varchar column = int). | definition + metadata | manual |
| SPD005 | 1 | Security | Dynamic SQL built from parameters | EXEC(@sql) / sp_executesql with text concatenated from procedure parameters without QUOTENAME or parameterisation. | definition | manual |
| SPD006 | 1 | Transactions | Transaction imbalance | BEGIN TRAN without COMMIT, or without TRY/CATCH or XACT_ABORT, so an error can leave a transaction open. | definition | manual |
| SPD007 | 1 | Error handling | Error swallowed in CATCH | A CATCH block that neither re-throws (THROW/RAISERROR) nor returns or records the error. | definition | manual |
| SPD008 | 1 | Parameter sensitivity | Catch-all predicate | (col = @p OR @p IS NULL): one cached plan serves very different parameter values. | definition | manual |
| SPD009 | 1 | Contract | SELECT * in a result | The result shape follows the table; adding a column changes the procedure's result contract. | definition | none |
| SPD010 | 1 | Style | Cursor | A cursor; often fine for small sets, slow for large ones. | definition | none |
| SPD011 | 1 | Contract | OUTPUT parameter never assigned | A parameter declared OUTPUT that the body never assigns. | definition | manual |
| SPD012 | 1 | Performance | Scalar user function in a predicate | A schema-qualified scalar function in WHERE runs per row unless SQL Server inlines it. | definition | none |
| SPM001 | 1 | Indexes | Overlapping indexes | Two indexes on a referenced table where one's keys are a left prefix of the other's. | metadata | manual |
| SPM002 | 1 | Indexes | Missing-index suggestion | The optimizer's missing-index DMV suggests an index on a referenced table (a hint, never applied automatically). | aggregated: missing-index DMV | manual |
| SPM003 | 1 | Statistics | Stale statistics | Statistics on a referenced table with many modifications since the last update. | metadata | manual |
| SPE001 | 1 | Execution | Expensive statement | One statement accounts for most of the procedure's CPU or reads. | captured or aggregated | manual |
| SPE002 | 1 | Execution | Failed executions | Captured executions that failed, with error numbers. | captured | manual |
| SPE003 | 1 | Execution | Cancelled or timed-out executions | Captured executions cancelled by the client (attention) or reported as timed out. | captured | manual |
| SPE004 | 1 | Parameter sensitivity | High duration variance | p95 duration far above the median across captured executions. | captured | manual |
| SPE005 | 1 | Waits | Duration far above CPU | Executions spend most of their time waiting (blocking, I/O, network), not computing. | captured | manual |
| SPE006 | 1 | Entity | Repeated identical calls (N+1) | The same procedure or query fingerprint called many times in one correlated application request. | captured (instrumented correlation) | manual |
| SPA001 | 1 | Memory | Spills to tempdb | Statements of this procedure reported sort/hash spills (plan cache totals). | aggregated: plan cache | manual |
| SPA002 | 1 | Memory | Excessive memory grant | Granted memory far above the memory used. | aggregated: plan cache | manual |
| SPA003 | 1 | Plans | Plan regression | Query Store holds plans of one query whose average durations differ widely. | aggregated: Query Store | manual |
| SPA004 | 1 | Concurrency | Deadlocks | Deadlock reports in system_health that name this procedure. | system_health (read-only) | manual |

Not evaluated: cardinality-estimate discrepancies (they need actual execution plans, which the profiler does not capture in production).
