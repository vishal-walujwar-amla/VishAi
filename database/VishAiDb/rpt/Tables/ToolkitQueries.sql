CREATE TABLE [rpt].[ToolkitQueries] (
    [Id]          INT             IDENTITY (1, 1) NOT NULL,
    [TabId]       INT             NOT NULL,
    [Category]    NVARCHAR (80)   NOT NULL,
    [Title]       NVARCHAR (200)  NOT NULL,
    [Description] NVARCHAR (1000) NULL,
    [Sql]         NVARCHAR (MAX)  NULL,
    [Url]         NVARCHAR (1000) NULL,
    [Scope]       NVARCHAR (10)   CONSTRAINT [DF_ToolkitQueries_Scope] DEFAULT ('any') NOT NULL,
    [Source]      NVARCHAR (120)  NULL,
    [CreatedUtc]  DATETIME2 (7)   NOT NULL,
    [UpdatedUtc]  DATETIME2 (7)   NOT NULL,
    [UpdatedBy]   NVARCHAR (100)  NULL,
    CONSTRAINT [PK_ToolkitQueries] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_ToolkitQueries_Tab]
    ON [rpt].[ToolkitQueries]([TabId] ASC, [Title] ASC);


GO

