CREATE TABLE [rpt].[ProfilerFixEvents] (
    [Id]          BIGINT          IDENTITY (1, 1) NOT NULL,
    [FixId]       BIGINT          NOT NULL,
    [CandidateId] BIGINT          NULL,
    [Utc]         DATETIME2 (7)   NOT NULL,
    [UserName]    NVARCHAR (100)  NULL,
    [Action]      NVARCHAR (40)   NOT NULL,
    [FromState]   NVARCHAR (30)   NULL,
    [ToState]     NVARCHAR (30)   NULL,
    [Note]        NVARCHAR (2000) NULL,
    [Environment] NVARCHAR (20)   NULL,
    [Details]     NVARCHAR (MAX)  NULL,
    CONSTRAINT [PK_ProfilerFixEvents] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_ProfilerFixEvents]
    ON [rpt].[ProfilerFixEvents]([FixId] ASC, [Utc] ASC);


GO

