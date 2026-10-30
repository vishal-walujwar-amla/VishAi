CREATE TABLE [rpt].[EtlMappingProfiles] (
    [Id]          INT            IDENTITY (1, 1) NOT NULL,
    [Name]        NVARCHAR (100) NOT NULL,
    [ProfileJson] NVARCHAR (MAX) NOT NULL,
    [UpdatedBy]   NVARCHAR (100) NULL,
    [UpdatedUtc]  DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_EtlMappingProfiles] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_EtlMappingProfiles_Name]
    ON [rpt].[EtlMappingProfiles]([Name] ASC);


GO

