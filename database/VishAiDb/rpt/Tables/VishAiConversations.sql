CREATE TABLE [rpt].[VishAiConversations] (
    [Id]         BIGINT         IDENTITY (1, 1) NOT NULL,
    [UserName]   NVARCHAR (100) NOT NULL,
    [Title]      NVARCHAR (200) NOT NULL,
    [CreatedUtc] DATETIME2 (7)  NOT NULL,
    [UpdatedUtc] DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_VishAiConversations] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_VishAiConversations_User]
    ON [rpt].[VishAiConversations]([UserName] ASC, [UpdatedUtc] ASC);


GO

