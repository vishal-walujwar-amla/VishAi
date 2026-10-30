CREATE TABLE [rpt].[DbaMetricSample] (
    [Id]           BIGINT         IDENTITY (1, 1) NOT NULL,
    [TargetId]     INT            NOT NULL,
    [Metric]       NVARCHAR (80)  NOT NULL,
    [Scope]        NVARCHAR (260) NOT NULL,
    [Value]        FLOAT (53)     NOT NULL,
    [Value2]       FLOAT (53)     NULL,
    [CollectedUtc] DATETIME2 (7)  NOT NULL,
    [Extra]        NVARCHAR (500) NULL,
    CONSTRAINT [PK_DbaMetricSample] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_DbaMetricSample]
    ON [rpt].[DbaMetricSample]([TargetId] ASC, [Metric] ASC, [Scope] ASC, [CollectedUtc] DESC);


GO

