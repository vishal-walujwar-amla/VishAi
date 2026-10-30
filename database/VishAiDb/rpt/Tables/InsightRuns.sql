CREATE TABLE [rpt].[InsightRuns] (
    [Id]           BIGINT         IDENTITY (1, 1) NOT NULL,
    [Kind]         NVARCHAR (20)  NOT NULL,
    [TargetId]     INT            NOT NULL,
    [TargetName]   NVARCHAR (100) NOT NULL,
    [DatabaseName] NVARCHAR (128) NULL,
    [CreatedUtc]   DATETIME2 (7)  NOT NULL,
    [Status]       NVARCHAR (20)  NOT NULL,
    [Score]        INT            NULL,
    [Summary]      NVARCHAR (500) NULL,
    [ResultJson]   NVARCHAR (MAX) NULL,
    [Error]        NVARCHAR (MAX) NULL,
    [DurationMs]   INT            CONSTRAINT [DF_InsightRuns_Dur] DEFAULT ((0)) NOT NULL,
    [TriggeredBy]  NVARCHAR (100) NULL,
    CONSTRAINT [PK_InsightRuns] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_InsightRuns_Kind_Target]
    ON [rpt].[InsightRuns]([Kind] ASC, [TargetId] ASC, [CreatedUtc] DESC);


GO

