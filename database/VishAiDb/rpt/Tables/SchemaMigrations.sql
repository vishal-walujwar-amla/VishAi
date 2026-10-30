CREATE TABLE [rpt].[SchemaMigrations] (
    [Id]          NVARCHAR (100) NOT NULL,
    [Description] NVARCHAR (500) NULL,
    [AppliedUtc]  DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_SchemaMigrations] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

