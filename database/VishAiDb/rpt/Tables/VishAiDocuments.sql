CREATE TABLE [rpt].[VishAiDocuments] (
    [Id]         BIGINT          IDENTITY (1, 1) NOT NULL,
    [Title]      NVARCHAR (300)  NOT NULL,
    [Kind]       NVARCHAR (10)   NOT NULL,
    [Url]        NVARCHAR (2000) NULL,
    [Text]       NVARCHAR (MAX)  NOT NULL,
    [ChunkCount] INT             NOT NULL,
    [CreatedBy]  NVARCHAR (100)  NULL,
    [CreatedUtc] DATETIME2 (7)   NOT NULL,
    [UpdatedUtc] DATETIME2 (7)   NOT NULL,
    CONSTRAINT [PK_VishAiDocuments] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

