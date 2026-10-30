CREATE TABLE [rpt].[DbaRecommendation] (
    [Id]                BIGINT          IDENTITY (1, 1) NOT NULL,
    [TargetId]          INT             NOT NULL,
    [DatabaseName]      NVARCHAR (128)  NULL,
    [ObjectName]        NVARCHAR (300)  NULL,
    [RuleId]            NVARCHAR (60)   NOT NULL,
    [RuleVersion]       INT             NOT NULL,
    [DedupeKey]         NVARCHAR (450)  NOT NULL,
    [Severity]          NVARCHAR (12)   NOT NULL,
    [Confidence]        NVARCHAR (10)   NOT NULL,
    [Title]             NVARCHAR (300)  NOT NULL,
    [Summary]           NVARCHAR (1500) NULL,
    [DetailJson]        NVARCHAR (MAX)  NULL,
    [Score]             FLOAT (53)      NOT NULL,
    [Status]            NVARCHAR (12)   NOT NULL,
    [FirstSeenUtc]      DATETIME2 (7)   NOT NULL,
    [LastSeenUtc]       DATETIME2 (7)   NOT NULL,
    [ResolvedUtc]       DATETIME2 (7)   NULL,
    [DismissedBy]       NVARCHAR (100)  NULL,
    [DismissedUtc]      DATETIME2 (7)   NULL,
    [DismissReason]     NVARCHAR (500)  NULL,
    [DismissedUntilUtc] DATETIME2 (7)   NULL,
    CONSTRAINT [PK_DbaRecommendation] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_DbaRecommendation_Status]
    ON [rpt].[DbaRecommendation]([Status] ASC, [Score] DESC);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_DbaRecommendation]
    ON [rpt].[DbaRecommendation]([TargetId] ASC, [DedupeKey] ASC);


GO

