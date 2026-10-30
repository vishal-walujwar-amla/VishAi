CREATE TABLE [rpt].[MigrationModules] (
    [Id]             INT            IDENTITY (1, 1) NOT NULL,
    [Name]           NVARCHAR (80)  NOT NULL,
    [DefinitionJson] NVARCHAR (MAX) NOT NULL,
    [UpdatedBy]      NVARCHAR (100) NULL,
    [UpdatedUtc]     DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_MigrationModules] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_MigrationModules_Name]
    ON [rpt].[MigrationModules]([Name] ASC);


GO

