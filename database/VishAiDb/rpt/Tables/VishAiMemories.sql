CREATE TABLE [rpt].[VishAiMemories] (
    [Id]         BIGINT         IDENTITY (1, 1) NOT NULL,
    [Text]       NVARCHAR (600) NOT NULL,
    [CreatedBy]  NVARCHAR (100) NULL,
    [CreatedUtc] DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_VishAiMemories] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

