CREATE TABLE [rpt].[VishAiSettings] (
    [Id]           INT            NOT NULL,
    [Enabled]      BIT            NOT NULL,
    [Name]         NVARCHAR (60)  NOT NULL,
    [Organisation] NVARCHAR (120) NOT NULL,
    [Instructions] NVARCHAR (MAX) NULL,
    [WebSearch]    BIT            NOT NULL,
    [UpdatedUtc]   DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_VishAiSettings] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

