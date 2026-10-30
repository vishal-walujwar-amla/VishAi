CREATE TABLE [rpt].[VishAiMessages] (
    [Id]             BIGINT         IDENTITY (1, 1) NOT NULL,
    [ConversationId] BIGINT         NOT NULL,
    [Role]           NVARCHAR (10)  NOT NULL,
    [Content]        NVARCHAR (MAX) NOT NULL,
    [SourcesJson]    NVARCHAR (MAX) NULL,
    [UsedWeb]        BIT            NOT NULL,
    [Rating]         INT            NULL,
    [CreatedUtc]     DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_VishAiMessages] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_VishAiMessages_Conv]
    ON [rpt].[VishAiMessages]([ConversationId] ASC);


GO

