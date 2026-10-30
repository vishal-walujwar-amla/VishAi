CREATE TABLE [rpt].[EtlSettings] (
    [Id]           INT            IDENTITY (1, 1) NOT NULL,
    [SettingsJson] NVARCHAR (MAX) NOT NULL,
    [UpdatedBy]    NVARCHAR (100) NULL,
    [UpdatedUtc]   DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_EtlSettings] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

