CREATE TABLE [rpt].[TuningRuns] (
    [Id]                  BIGINT         IDENTITY (1, 1) NOT NULL,
    [TargetId]            INT            NOT NULL,
    [TargetName]          NVARCHAR (100) NOT NULL,
    [DatabaseName]        NVARCHAR (128) NULL,
    [CreatedUtc]          DATETIME2 (7)  CONSTRAINT [DF_TuningRuns_Created] DEFAULT (sysutcdatetime()) NOT NULL,
    [Status]              NVARCHAR (20)  NOT NULL,
    [Summary]             NVARCHAR (MAX) NULL,
    [RecommendationsJson] NVARCHAR (MAX) NULL,
    [Error]               NVARCHAR (MAX) NULL,
    [Model]               NVARCHAR (100) NULL,
    [TriggeredBy]         NVARCHAR (100) NULL,
    CONSTRAINT [PK_TuningRuns] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_TuningRuns_Target_Created]
    ON [rpt].[TuningRuns]([TargetId] ASC, [CreatedUtc] DESC);


GO

