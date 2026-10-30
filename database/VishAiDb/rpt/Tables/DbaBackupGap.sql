CREATE TABLE [rpt].[DbaBackupGap] (
    [Id]            BIGINT         IDENTITY (1, 1) NOT NULL,
    [TargetId]      INT            NOT NULL,
    [DatabaseName]  NVARCHAR (128) NOT NULL,
    [Kind]          NVARCHAR (20)  NOT NULL,
    [ScheduledUtc]  DATETIME2 (7)  NOT NULL,
    [ExpectedByUtc] DATETIME2 (7)  NOT NULL,
    [DeadlineUtc]   DATETIME2 (7)  NOT NULL,
    [WindowEndUtc]  DATETIME2 (7)  NOT NULL,
    [Status]        NVARCHAR (20)  NOT NULL,
    [CompletedUtc]  DATETIME2 (7)  NULL,
    [DelayMinutes]  INT            NULL,
    [Evidence]      NVARCHAR (800) NULL,
    [EvaluatedUtc]  DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_DbaBackupGap] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_DbaBackupGap]
    ON [rpt].[DbaBackupGap]([TargetId] ASC, [DatabaseName] ASC, [Kind] ASC, [ScheduledUtc] ASC);


GO

