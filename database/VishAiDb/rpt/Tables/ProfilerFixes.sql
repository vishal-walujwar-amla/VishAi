CREATE TABLE [rpt].[ProfilerFixes] (
    [Id]                  BIGINT          IDENTITY (1, 1) NOT NULL,
    [TargetId]            INT             NOT NULL,
    [SchemaName]          NVARCHAR (128)  NOT NULL,
    [ProcName]            NVARCHAR (128)  NOT NULL,
    [Title]               NVARCHAR (300)  NOT NULL,
    [Severity]            NVARCHAR (10)   NOT NULL,
    [State]               NVARCHAR (30)   NOT NULL,
    [FindingIds]          NVARCHAR (1000) NOT NULL,
    [AnalysisId]          BIGINT          NULL,
    [CandidateId]         BIGINT          NULL,
    [ApprovedCandidateId] BIGINT          NULL,
    [Environment]         NVARCHAR (20)   NOT NULL,
    [CreatedBy]           NVARCHAR (100)  NULL,
    [CreatedUtc]          DATETIME2 (7)   NOT NULL,
    [UpdatedUtc]          DATETIME2 (7)   NOT NULL,
    [SessionId]           BIGINT          NULL,
    [CallId]              BIGINT          NULL,
    CONSTRAINT [PK_ProfilerFixes] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_ProfilerFixes_State]
    ON [rpt].[ProfilerFixes]([State] ASC);


GO

