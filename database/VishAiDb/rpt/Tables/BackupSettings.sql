CREATE TABLE [rpt].[BackupSettings] (
    [Id]                         INT             NOT NULL,
    [StorageConnectionProtected] NVARCHAR (4000) NULL,
    [Container]                  NVARCHAR (63)   NOT NULL,
    [LinkExpiryHours]            INT             NOT NULL,
    [TenantId]                   NVARCHAR (100)  NULL,
    [ClientId]                   NVARCHAR (100)  NULL,
    [ClientSecretProtected]      NVARCHAR (4000) NULL,
    [SubscriptionId]             NVARCHAR (100)  NULL,
    [ResourceGroup]              NVARCHAR (200)  NULL,
    [UpdatedUtc]                 DATETIME2 (7)   NOT NULL,
    [StagingConnectionProtected] NVARCHAR (4000) NULL,
    CONSTRAINT [PK_BackupSettings] PRIMARY KEY CLUSTERED ([Id] ASC),
    CONSTRAINT [CK_BackupSettings_Singleton] CHECK ([Id]=(1))
);


GO

