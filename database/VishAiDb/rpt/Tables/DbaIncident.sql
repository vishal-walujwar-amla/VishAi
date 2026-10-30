CREATE TABLE [rpt].[DbaIncident] (
    [Id]                 BIGINT         IDENTITY (1, 1) NOT NULL,
    [DedupeKey]          NVARCHAR (300) NOT NULL,
    [TargetId]           INT            NOT NULL,
    [DatabaseName]       NVARCHAR (128) NULL,
    [RuleId]             NVARCHAR (60)  NOT NULL,
    [Title]              NVARCHAR (300) NOT NULL,
    [Severity]           NVARCHAR (12)  NOT NULL,
    [Status]             NVARCHAR (20)  NOT NULL,
    [OpenedUtc]          DATETIME2 (7)  NOT NULL,
    [LastSeenUtc]        DATETIME2 (7)  NOT NULL,
    [ResolvedUtc]        DATETIME2 (7)  NULL,
    [AckedBy]            NVARCHAR (100) NULL,
    [AckedUtc]           DATETIME2 (7)  NULL,
    [EscalationLevel]    INT            NOT NULL,
    [LastNotifiedUtc]    DATETIME2 (7)  NULL,
    [NextReminderUtc]    DATETIME2 (7)  NULL,
    [Occurrences]        INT            NOT NULL,
    [GapCount]           INT            NOT NULL,
    [SuppressedUntilUtc] DATETIME2 (7)  NULL,
    [SuppressionReason]  NVARCHAR (300) NULL,
    [DetailJson]         NVARCHAR (MAX) NULL,
    CONSTRAINT [PK_DbaIncident] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_DbaIncident_Active]
    ON [rpt].[DbaIncident]([DedupeKey] ASC) WHERE ([Status]<>'Resolved');


GO

CREATE NONCLUSTERED INDEX [IX_DbaIncident_Status]
    ON [rpt].[DbaIncident]([Status] ASC, [Severity] ASC, [OpenedUtc] DESC);


GO

CREATE NONCLUSTERED INDEX [IX_DbaIncident_Key]
    ON [rpt].[DbaIncident]([DedupeKey] ASC, [Status] ASC);


GO

