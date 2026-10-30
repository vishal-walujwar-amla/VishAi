CREATE TABLE [rpt].[ProfilerFindings] (
    [Id]             BIGINT          IDENTITY (1, 1) NOT NULL,
    [AnalysisId]     BIGINT          NOT NULL,
    [TargetId]       INT             NOT NULL,
    [SchemaName]     NVARCHAR (128)  NOT NULL,
    [ProcName]       NVARCHAR (128)  NOT NULL,
    [RuleId]         NVARCHAR (20)   NOT NULL,
    [RuleVersion]    INT             NOT NULL,
    [Severity]       NVARCHAR (10)   NOT NULL,
    [Confidence]     NVARCHAR (20)   NOT NULL,
    [Title]          NVARCHAR (300)  NOT NULL,
    [Evidence]       NVARCHAR (MAX)  NOT NULL,
    [EvidenceKind]   NVARCHAR (100)  NOT NULL,
    [Line]           INT             NULL,
    [Col]            INT             NULL,
    [Recommendation] NVARCHAR (2000) NOT NULL,
    [Tradeoffs]      NVARCHAR (2000) NOT NULL,
    [Validation]     NVARCHAR (2000) NOT NULL,
    [FixSupport]     NVARCHAR (20)   NOT NULL,
    CONSTRAINT [PK_ProfilerFindings] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_ProfilerFindings]
    ON [rpt].[ProfilerFindings]([AnalysisId] ASC);


GO

