CREATE TABLE [rpt].[MonitorSamples] (
    [Id]          BIGINT        IDENTITY (1, 1) NOT NULL,
    [TargetId]    INT           NOT NULL,
    [SampledUtc]  DATETIME2 (7) NOT NULL,
    [State]       TINYINT       NOT NULL,
    [Cpu]         FLOAT (53)    NULL,
    [Memory]      FLOAT (53)    NULL,
    [OsMemUsed]   FLOAT (53)    NULL,
    [DataIo]      FLOAT (53)    NULL,
    [LogWrite]    FLOAT (53)    NULL,
    [Worker]      FLOAT (53)    NULL,
    [MinDiskFree] FLOAT (53)    NULL,
    [LogUsed]     FLOAT (53)    NULL,
    [BatchReqSec] FLOAT (53)    NULL,
    [Ple]         INT           NULL,
    [Sessions]    INT           NULL,
    [Active]      INT           NULL,
    [Blocked]     INT           NULL,
    [LongestSec]  INT           NULL,
    [Connections] INT           NULL,
    [Deadlocks]   INT           NULL,
    [PollMs]      INT           NOT NULL,
    CONSTRAINT [PK_MonitorSamples] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_MonitorSamples_Target_Time]
    ON [rpt].[MonitorSamples]([TargetId] ASC, [SampledUtc] DESC);


GO

