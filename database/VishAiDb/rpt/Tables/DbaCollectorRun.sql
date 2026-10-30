CREATE TABLE [rpt].[DbaCollectorRun] (
    [Id]            BIGINT          IDENTITY (1, 1) NOT NULL,
    [TargetId]      INT             NOT NULL,
    [Collector]     NVARCHAR (60)   NOT NULL,
    [StartedUtc]    DATETIME2 (7)   NOT NULL,
    [DurationMs]    INT             NOT NULL,
    [Status]        NVARCHAR (20)   NOT NULL,
    [Rows]          INT             NOT NULL,
    [Completeness]  NVARCHAR (10)   NOT NULL,
    [Error]         NVARCHAR (1500) NULL,
    [SourceTimeUtc] DATETIME2 (7)   NULL,
    CONSTRAINT [PK_DbaCollectorRun] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_DbaCollectorRun]
    ON [rpt].[DbaCollectorRun]([TargetId] ASC, [Collector] ASC, [StartedUtc] DESC);


GO

