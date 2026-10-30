/*
  VishAi SQL Profiler: remove leftover capture sessions created by the application (names VishAi_Prof_*).
  The application cleans up after itself (stop at the end of a capture, recovery after a restart, and the "Clean up" button);
  this script is for a server the application can no longer reach. It never touches any other event session
  (system_health, AlwaysOn_health, telemetry, DBA team sessions...).

  SQL Server / Managed Instance: run in master.   Azure SQL Database: run in the user database.
  Preview first: set @Execute = 0 to only list what would be removed.
*/
SET NOCOUNT ON;
DECLARE @Execute bit = 0;
DECLARE @azure bit = CASE WHEN CAST(SERVERPROPERTY('EngineEdition') AS int) = 5 THEN 1 ELSE 0 END;
DECLARE @sessions TABLE (name sysname PRIMARY KEY, running bit);

IF @azure = 1
    INSERT @sessions SELECT d.name, CASE WHEN r.name IS NULL THEN 0 ELSE 1 END FROM sys.database_event_sessions d LEFT JOIN sys.dm_xe_database_sessions r ON r.name = d.name WHERE d.name LIKE N'VishAi[_]Prof[_]%';
ELSE
    INSERT @sessions SELECT d.name, CASE WHEN r.name IS NULL THEN 0 ELSE 1 END FROM sys.server_event_sessions d LEFT JOIN sys.dm_xe_sessions r ON r.name = d.name WHERE d.name LIKE N'VishAi[_]Prof[_]%';

SELECT name, running, CASE WHEN @Execute = 1 THEN N'removed' ELSE N'would be removed (set @Execute = 1)' END AS action FROM @sessions;

IF @Execute = 1
BEGIN
    DECLARE @n sysname, @sql nvarchar(400), @scope nvarchar(10) = CASE WHEN @azure = 1 THEN N'DATABASE' ELSE N'SERVER' END;
    DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT name FROM @sessions;
    OPEN c; FETCH NEXT FROM c INTO @n;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        IF @n LIKE N'VishAi[_]Prof[_]%'      -- belt and braces: only the application's own sessions
        BEGIN
            IF EXISTS (SELECT 1 FROM @sessions WHERE name = @n AND running = 1)
            BEGIN SET @sql = N'ALTER EVENT SESSION ' + QUOTENAME(@n) + N' ON ' + @scope + N' STATE = STOP;'; EXEC (@sql); END
            SET @sql = N'DROP EVENT SESSION ' + QUOTENAME(@n) + N' ON ' + @scope + N';'; EXEC (@sql);
        END
        FETCH NEXT FROM c INTO @n;
    END
    CLOSE c; DEALLOCATE c;
END
