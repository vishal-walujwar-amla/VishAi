CREATE TABLE [rpt].[DbaCollectorSchedule] (
    [TargetId]            INT            NOT NULL,
    [Collector]           NVARCHAR (60)  NOT NULL,
    [NextDueUtc]          DATETIME2 (7)  NOT NULL,
    [LeaseOwner]          NVARCHAR (100) NULL,
    [LeaseUntilUtc]       DATETIME2 (7)  NULL,
    [LastStartedUtc]      DATETIME2 (7)  NULL,
    [LastFinishedUtc]     DATETIME2 (7)  NULL,
    [LastStatus]          NVARCHAR (20)  NULL,
    [ConsecutiveFailures] INT            CONSTRAINT [DF_DbaSched_F] DEFAULT ((0)) NOT NULL,
    CONSTRAINT [PK_DbaCollectorSchedule] PRIMARY KEY CLUSTERED ([TargetId] ASC, [Collector] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_DbaCollectorSchedule_Due]
    ON [rpt].[DbaCollectorSchedule]([NextDueUtc] ASC)
    INCLUDE([LeaseUntilUtc]);


GO

