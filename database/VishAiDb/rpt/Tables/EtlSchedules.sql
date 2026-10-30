CREATE TABLE [rpt].[EtlSchedules] (
    [Id]           INT              IDENTITY (1, 1) NOT NULL,
    [Name]         NVARCHAR (100)   NOT NULL,
    [PlanId]       INT              NOT NULL,
    [Cron]         NVARCHAR (100)   NOT NULL,
    [TimeZoneId]   NVARCHAR (100)   NOT NULL,
    [Enabled]      BIT              NOT NULL,
    [ApprovedBy]   NVARCHAR (100)   NULL,
    [ApprovedUtc]  DATETIME2 (7)    NULL,
    [ApprovedHash] NVARCHAR (40)    NULL,
    [LastRunId]    UNIQUEIDENTIFIER NULL,
    [LastRunUtc]   DATETIME2 (7)    NULL,
    [LastState]    NVARCHAR (20)    NULL,
    CONSTRAINT [PK_EtlSchedules] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

