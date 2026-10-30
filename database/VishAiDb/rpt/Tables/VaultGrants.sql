CREATE TABLE [rpt].[VaultGrants] (
    [Id]         INT            IDENTITY (1, 1) NOT NULL,
    [UserName]   NVARCHAR (100) NOT NULL,
    [CanRun]     BIT            CONSTRAINT [DF_VaultGrants_Run] DEFAULT ((0)) NOT NULL,
    [CanReveal]  BIT            CONSTRAINT [DF_VaultGrants_Reveal] DEFAULT ((0)) NOT NULL,
    [Sheets]     NVARCHAR (300) NULL,
    [GrantedBy]  NVARCHAR (100) NULL,
    [UpdatedUtc] DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_VaultGrants] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_VaultGrants_User]
    ON [rpt].[VaultGrants]([UserName] ASC);


GO

