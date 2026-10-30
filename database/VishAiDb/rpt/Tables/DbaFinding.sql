CREATE TABLE [rpt].[DbaFinding] (
    [Id]                BIGINT          IDENTITY (1, 1) NOT NULL,
    [TargetId]          INT             NOT NULL,
    [DatabaseName]      NVARCHAR (128)  NULL,
    [ObjectName]        NVARCHAR (260)  NULL,
    [RuleId]            NVARCHAR (60)   NOT NULL,
    [RuleVersion]       INT             NOT NULL,
    [DedupeKey]         NVARCHAR (300)  NOT NULL,
    [Severity]          NVARCHAR (12)   NOT NULL,
    [Status]            NVARCHAR (30)   NOT NULL,
    [Confidence]        NVARCHAR (10)   NOT NULL,
    [Title]             NVARCHAR (300)  NOT NULL,
    [Summary]           NVARCHAR (1500) NULL,
    [DetailJson]        NVARCHAR (MAX)  NULL,
    [FirstSeenUtc]      DATETIME2 (7)   NOT NULL,
    [LastSeenUtc]       DATETIME2 (7)   NOT NULL,
    [ConsecutiveHits]   INT             NOT NULL,
    [ConsecutiveClears] INT             NOT NULL,
    [Active]            BIT             NOT NULL,
    [IncidentId]        BIGINT          NULL,
    [SustainedRequired] INT             CONSTRAINT [DF_DbaFinding_Sustained] DEFAULT ((1)) NOT NULL,
    CONSTRAINT [PK_DbaFinding] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_DbaFinding_Key]
    ON [rpt].[DbaFinding]([DedupeKey] ASC);


GO

CREATE NONCLUSTERED INDEX [IX_DbaFinding_Target]
    ON [rpt].[DbaFinding]([TargetId] ASC, [Active] ASC);


GO

