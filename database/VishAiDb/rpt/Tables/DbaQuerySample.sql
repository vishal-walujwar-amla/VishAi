CREATE TABLE [rpt].[DbaQuerySample] (
    [Id]                 BIGINT         IDENTITY (1, 1) NOT NULL,
    [TargetId]           INT            NOT NULL,
    [CollectedUtc]       DATETIME2 (7)  NOT NULL,
    [QueryHash]          NVARCHAR (40)  NOT NULL,
    [DatabaseName]       NVARCHAR (128) NULL,
    [ExecutionCount]     BIGINT         NOT NULL,
    [TotalCpuMs]         BIGINT         NOT NULL,
    [TotalElapsedMs]     BIGINT         NOT NULL,
    [TotalLogicalReads]  BIGINT         NOT NULL,
    [TotalLogicalWrites] BIGINT         NOT NULL,
    [TotalRows]          BIGINT         NOT NULL,
    [PlanCreatedUtc]     DATETIME2 (7)  NULL,
    [SqlStartUtc]        DATETIME2 (7)  NULL,
    [StatementText]      NVARCHAR (600) NULL,
    [HasQueryStore]      BIT            CONSTRAINT [DF_DbaQuerySample_Qs] DEFAULT ((0)) NOT NULL,
    CONSTRAINT [PK_DbaQuerySample] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_DbaQuerySample]
    ON [rpt].[DbaQuerySample]([TargetId] ASC, [QueryHash] ASC, [CollectedUtc] DESC);


GO

CREATE NONCLUSTERED INDEX [IX_DbaQuerySample_Time]
    ON [rpt].[DbaQuerySample]([TargetId] ASC, [CollectedUtc] DESC);


GO

