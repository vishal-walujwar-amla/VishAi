CREATE TABLE [rpt].[BackupStorageAccounts] (
    [Id]                  INT             IDENTITY (1, 1) NOT NULL,
    [Name]                NVARCHAR (100)  NOT NULL,
    [ConnectionProtected] NVARCHAR (4000) NOT NULL,
    [Container]           NVARCHAR (63)   NOT NULL,
    [LinkExpiryHours]     INT             CONSTRAINT [DF_BackupStorageAccounts_Link] DEFAULT ((72)) NOT NULL,
    [CreatedUtc]          DATETIME2 (7)   CONSTRAINT [DF_BackupStorageAccounts_Created] DEFAULT (sysutcdatetime()) NOT NULL,
    [UpdatedUtc]          DATETIME2 (7)   CONSTRAINT [DF_BackupStorageAccounts_Updated] DEFAULT (sysutcdatetime()) NOT NULL,
    CONSTRAINT [PK_BackupStorageAccounts] PRIMARY KEY CLUSTERED ([Id] ASC),
    CONSTRAINT [UQ_BackupStorageAccounts_Name] UNIQUE NONCLUSTERED ([Name] ASC)
);


GO

