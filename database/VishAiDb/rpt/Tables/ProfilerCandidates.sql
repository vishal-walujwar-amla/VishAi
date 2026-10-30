CREATE TABLE [rpt].[ProfilerCandidates] (
    [Id]                 BIGINT          IDENTITY (1, 1) NOT NULL,
    [FixId]              BIGINT          NOT NULL,
    [Version]            INT             NOT NULL,
    [Kind]               NVARCHAR (20)   NOT NULL,
    [Author]             NVARCHAR (100)  NULL,
    [CreatedUtc]         DATETIME2 (7)   NOT NULL,
    [OriginalDefinition] NVARCHAR (MAX)  NOT NULL,
    [OriginalHash]       NVARCHAR (64)   NOT NULL,
    [ProposedDefinition] NVARCHAR (MAX)  NOT NULL,
    [ProposedHash]       NVARCHAR (64)   NOT NULL,
    [ForwardScript]      NVARCHAR (MAX)  NOT NULL,
    [RollbackScript]     NVARCHAR (MAX)  NOT NULL,
    [RollbackLimits]     NVARCHAR (2000) NOT NULL,
    [Explanation]        NVARCHAR (MAX)  NOT NULL,
    [RuleIds]            NVARCHAR (400)  NOT NULL,
    [Checks]             NVARCHAR (MAX)  NOT NULL,
    [Expectations]       NVARCHAR (MAX)  NOT NULL,
    [AnsiNulls]          BIT             NOT NULL,
    [QuotedIdentifier]   BIT             NOT NULL,
    CONSTRAINT [PK_ProfilerCandidates] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_ProfilerCandidates]
    ON [rpt].[ProfilerCandidates]([FixId] ASC, [Version] ASC);


GO

