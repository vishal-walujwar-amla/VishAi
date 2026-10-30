CREATE TABLE [rpt].[ChangeAuditRuns] (
    [Id]              BIGINT         IDENTITY (1, 1) NOT NULL,
    [TargetId]        INT            NOT NULL,
    [TargetName]      NVARCHAR (100) NOT NULL,
    [DatabaseName]    NVARCHAR (128) NULL,
    [FromTime]        DATETIME2 (7)  NOT NULL,
    [ToTime]          DATETIME2 (7)  NOT NULL,
    [OptionsJson]     NVARCHAR (MAX) NULL,
    [Status]          NVARCHAR (20)  NOT NULL,
    [Summary]         NVARCHAR (500) NULL,
    [ReportProtected] NVARCHAR (MAX) NULL,
    [Error]           NVARCHAR (MAX) NULL,
    [CreatedUtc]      DATETIME2 (7)  CONSTRAINT [DF_ChangeAuditRuns_Created] DEFAULT (sysutcdatetime()) NOT NULL,
    [FinishedUtc]     DATETIME2 (7)  NULL,
    [TriggeredBy]     NVARCHAR (100) NULL,
    CONSTRAINT [PK_ChangeAuditRuns] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_ChangeAuditRuns_Target_Created]
    ON [rpt].[ChangeAuditRuns]([TargetId] ASC, [CreatedUtc] DESC);


GO

