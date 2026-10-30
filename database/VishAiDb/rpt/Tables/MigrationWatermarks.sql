CREATE TABLE [rpt].[MigrationWatermarks] (
    [Id]         INT            IDENTITY (1, 1) NOT NULL,
    [Scope]      NVARCHAR (400) NOT NULL,
    [TableName]  NVARCHAR (260) NOT NULL,
    [Kind]       NVARCHAR (20)  NULL,
    [Value]      NVARCHAR (200) NOT NULL,
    [UpdatedUtc] DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_MigrationWatermarks] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_MigrationWatermarks_Scope]
    ON [rpt].[MigrationWatermarks]([Scope] ASC, [TableName] ASC);


GO

