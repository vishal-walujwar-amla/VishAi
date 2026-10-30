CREATE TABLE [rpt].[ToolkitTabs] (
    [Id]         INT            IDENTITY (1, 1) NOT NULL,
    [Name]       NVARCHAR (60)  NOT NULL,
    [Kind]       NVARCHAR (10)  NOT NULL,
    [Sort]       INT            CONSTRAINT [DF_ToolkitTabs_Sort] DEFAULT ((0)) NOT NULL,
    [CreatedUtc] DATETIME2 (7)  NOT NULL,
    [CreatedBy]  NVARCHAR (100) NULL,
    CONSTRAINT [PK_ToolkitTabs] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

