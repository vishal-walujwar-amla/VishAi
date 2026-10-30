CREATE TABLE [rpt].[DbaJobOutcome] (
    [Id]          BIGINT         IDENTITY (1, 1) NOT NULL,
    [TargetId]    INT            NOT NULL,
    [JobName]     NVARCHAR (200) NOT NULL,
    [RunUtc]      DATETIME2 (7)  NOT NULL,
    [Outcome]     NVARCHAR (20)  NOT NULL,
    [DurationSec] INT            NOT NULL,
    [Message]     NVARCHAR (400) NULL,
    CONSTRAINT [PK_DbaJobOutcome] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_DbaJobOutcome]
    ON [rpt].[DbaJobOutcome]([TargetId] ASC, [RunUtc] DESC);


GO

