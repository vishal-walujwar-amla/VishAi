CREATE TABLE [rpt].[DbaOutbox] (
    [Id]                BIGINT          IDENTITY (1, 1) NOT NULL,
    [IncidentId]        BIGINT          NULL,
    [ChannelId]         INT             NOT NULL,
    [Kind]              NVARCHAR (20)   NOT NULL,
    [Subject]           NVARCHAR (400)  NOT NULL,
    [Body]              NVARCHAR (MAX)  NOT NULL,
    [Recipients]        NVARCHAR (1000) NOT NULL,
    [Status]            NVARCHAR (12)   NOT NULL,
    [Attempts]          INT             NOT NULL,
    [NextAttemptUtc]    DATETIME2 (7)   NOT NULL,
    [LeaseOwner]        NVARCHAR (100)  NULL,
    [LeaseUntilUtc]     DATETIME2 (7)   NULL,
    [CreatedUtc]        DATETIME2 (7)   NOT NULL,
    [SentUtc]           DATETIME2 (7)   NULL,
    [ProviderMessageId] NVARCHAR (200)  NULL,
    [LastError]         NVARCHAR (1500) NULL,
    [DedupeKey]         NVARCHAR (300)  NULL,
    [TextBody]          NVARCHAR (1200) NULL,
    CONSTRAINT [PK_DbaOutbox] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_DbaOutbox_Dedupe]
    ON [rpt].[DbaOutbox]([DedupeKey] ASC) WHERE ([DedupeKey] IS NOT NULL);


GO

CREATE NONCLUSTERED INDEX [IX_DbaOutbox_Incident]
    ON [rpt].[DbaOutbox]([IncidentId] ASC);


GO

CREATE NONCLUSTERED INDEX [IX_DbaOutbox_Due]
    ON [rpt].[DbaOutbox]([Status] ASC, [NextAttemptUtc] ASC);


GO

