CREATE TABLE [rpt].[DbaDeadlockEvent] (
    [Id]           BIGINT          IDENTITY (1, 1) NOT NULL,
    [TargetId]     INT             NOT NULL,
    [DeadlockKey]  NVARCHAR (64)   NOT NULL,
    [OccurredUtc]  DATETIME2 (7)   NOT NULL,
    [CollectedUtc] DATETIME2 (7)   NOT NULL,
    [VictimCount]  INT             NOT NULL,
    [ProcessCount] INT             NOT NULL,
    [Databases]    NVARCHAR (300)  NULL,
    [Objects]      NVARCHAR (600)  NULL,
    [Summary]      NVARCHAR (1000) NULL,
    [GraphJson]    NVARCHAR (MAX)  NULL,
    CONSTRAINT [PK_DbaDeadlockEvent] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_DbaDeadlockEvent]
    ON [rpt].[DbaDeadlockEvent]([TargetId] ASC, [DeadlockKey] ASC);


GO

CREATE NONCLUSTERED INDEX [IX_DbaDeadlockEvent_Time]
    ON [rpt].[DbaDeadlockEvent]([TargetId] ASC, [OccurredUtc] DESC);


GO

