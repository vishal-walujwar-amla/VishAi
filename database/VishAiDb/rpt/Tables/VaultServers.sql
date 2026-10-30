CREATE TABLE [rpt].[VaultServers] (
    [Id]                INT             IDENTITY (1, 1) NOT NULL,
    [Sheet]             NVARCHAR (30)   NOT NULL,
    [Name]              NVARCHAR (100)  NOT NULL,
    [Host]              NVARCHAR (200)  NOT NULL,
    [DatabaseName]      NVARCHAR (128)  NULL,
    [UserName]          NVARCHAR (128)  NULL,
    [PasswordProtected] NVARCHAR (MAX)  NULL,
    [Environment]       NVARCHAR (40)   NULL,
    [Notes]             NVARCHAR (2000) NULL,
    [AllowChanges]      BIT             CONSTRAINT [DF_VaultServers_Allow] DEFAULT ((0)) NOT NULL,
    [TrustCert]         BIT             CONSTRAINT [DF_VaultServers_Trust] DEFAULT ((1)) NOT NULL,
    [CreatedUtc]        DATETIME2 (7)   NOT NULL,
    [UpdatedUtc]        DATETIME2 (7)   NOT NULL,
    [UpdatedBy]         NVARCHAR (100)  NULL,
    CONSTRAINT [PK_VaultServers] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

