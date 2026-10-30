CREATE TABLE [rpt].[DbaConfigSnapshot] (
    [Id]           BIGINT         IDENTITY (1, 1) NOT NULL,
    [TargetId]     INT            NOT NULL,
    [CollectedUtc] DATETIME2 (7)  NOT NULL,
    [Kind]         NVARCHAR (20)  NOT NULL,
    [ScopeName]    NVARCHAR (128) NOT NULL,
    [Hash]         NVARCHAR (64)  NOT NULL,
    [Json]         NVARCHAR (MAX) NOT NULL,
    CONSTRAINT [PK_DbaConfigSnapshot] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_DbaConfigSnapshot]
    ON [rpt].[DbaConfigSnapshot]([TargetId] ASC, [Kind] ASC, [ScopeName] ASC, [CollectedUtc] DESC);


GO

