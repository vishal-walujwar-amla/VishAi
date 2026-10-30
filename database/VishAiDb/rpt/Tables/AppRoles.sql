CREATE TABLE [rpt].[AppRoles] (
    [Id]          INT            IDENTITY (1, 1) NOT NULL,
    [Name]        NVARCHAR (60)  NOT NULL,
    [Description] NVARCHAR (300) NULL,
    [Permissions] NVARCHAR (MAX) NOT NULL,
    [CreatedUtc]  DATETIME2 (7)  NOT NULL,
    [CreatedBy]   NVARCHAR (100) NULL,
    CONSTRAINT [PK_AppRoles] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_AppRoles_Name]
    ON [rpt].[AppRoles]([Name] ASC);


GO

