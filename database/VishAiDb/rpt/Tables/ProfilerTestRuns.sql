CREATE TABLE [rpt].[ProfilerTestRuns] (
    [Id]           BIGINT         IDENTITY (1, 1) NOT NULL,
    [FixId]        BIGINT         NOT NULL,
    [CandidateId]  BIGINT         NOT NULL,
    [TestTargetId] INT            NOT NULL,
    [StartedUtc]   DATETIME2 (7)  NOT NULL,
    [FinishedUtc]  DATETIME2 (7)  NULL,
    [By]           NVARCHAR (100) NULL,
    [Status]       NVARCHAR (20)  NOT NULL,
    [Passed]       BIT            NOT NULL,
    [Result]       NVARCHAR (MAX) NOT NULL,
    CONSTRAINT [PK_ProfilerTestRuns] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_ProfilerTestRuns]
    ON [rpt].[ProfilerTestRuns]([FixId] ASC, [CandidateId] ASC);


GO

