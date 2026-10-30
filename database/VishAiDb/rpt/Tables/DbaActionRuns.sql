CREATE TABLE [rpt].[DbaActionRuns] (
    [Id]           BIGINT         IDENTITY (1, 1) NOT NULL,
    [TargetId]     INT            NOT NULL,
    [TargetName]   NVARCHAR (100) NOT NULL,
    [ActionKey]    NVARCHAR (50)  NOT NULL,
    [Summary]      NVARCHAR (500) NOT NULL,
    [DatabaseName] NVARCHAR (128) NULL,
    [Sql]          NVARCHAR (MAX) NOT NULL,
    [Status]       NVARCHAR (20)  NOT NULL,
    [CreatedUtc]   DATETIME2 (7)  CONSTRAINT [DF_DbaActionRuns_Created] DEFAULT (sysutcdatetime()) NOT NULL,
    [StartedUtc]   DATETIME2 (7)  NULL,
    [FinishedUtc]  DATETIME2 (7)  NULL,
    [DurationMs]   INT            CONSTRAINT [DF_DbaActionRuns_Dur] DEFAULT ((0)) NOT NULL,
    [Messages]     NVARCHAR (MAX) NULL,
    [ResultJson]   NVARCHAR (MAX) NULL,
    [Error]        NVARCHAR (MAX) NULL,
    [TriggeredBy]  NVARCHAR (100) NULL,
    CONSTRAINT [PK_DbaActionRuns] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_DbaActionRuns_Target_Created]
    ON [rpt].[DbaActionRuns]([TargetId] ASC, [CreatedUtc] DESC);


GO

