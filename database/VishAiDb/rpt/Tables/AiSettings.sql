CREATE TABLE [rpt].[AiSettings] (
    [Id]              INT             NOT NULL,
    [ApiKeyProtected] NVARCHAR (4000) NULL,
    [Model]           NVARCHAR (100)  NOT NULL,
    [RedactLiterals]  BIT             CONSTRAINT [DF_AiSettings_Redact] DEFAULT ((1)) NOT NULL,
    [UpdatedUtc]      DATETIME2 (7)   NOT NULL,
    [WorkspaceId]     NVARCHAR (100)  NULL,
    CONSTRAINT [PK_AiSettings] PRIMARY KEY CLUSTERED ([Id] ASC),
    CONSTRAINT [CK_AiSettings_Singleton] CHECK ([Id]=(1))
);


GO

