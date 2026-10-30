CREATE TABLE [rpt].[MigrationConnections] (
    [Id]         INT            IDENTITY (1, 1) NOT NULL,
    [Name]       NVARCHAR (100) NOT NULL,
    [Protected]  NVARCHAR (MAX) NOT NULL,
    [Summary]    NVARCHAR (300) NOT NULL,
    [Note]       NVARCHAR (500) NULL,
    [CreatedBy]  NVARCHAR (100) NULL,
    [CreatedUtc] DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_MigrationConnections] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_MigrationConnections_Name]
    ON [rpt].[MigrationConnections]([Name] ASC);


GO

