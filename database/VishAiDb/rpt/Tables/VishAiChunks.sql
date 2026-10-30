CREATE TABLE [rpt].[VishAiChunks] (
    [Id]         BIGINT         IDENTITY (1, 1) NOT NULL,
    [DocumentId] BIGINT         NOT NULL,
    [Ordinal]    INT            NOT NULL,
    [Text]       NVARCHAR (MAX) NOT NULL,
    CONSTRAINT [PK_VishAiChunks] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_VishAiChunks_Doc]
    ON [rpt].[VishAiChunks]([DocumentId] ASC);


GO

