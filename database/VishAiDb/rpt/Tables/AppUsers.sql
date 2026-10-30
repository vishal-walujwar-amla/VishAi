CREATE TABLE [rpt].[AppUsers] (
    [Id]             INT            IDENTITY (1, 1) NOT NULL,
    [UserName]       NVARCHAR (100) NOT NULL,
    [DisplayName]    NVARCHAR (150) NOT NULL,
    [Email]          NVARCHAR (200) NULL,
    [PasswordHash]   NVARCHAR (500) NOT NULL,
    [Role]           NVARCHAR (60)  NOT NULL,
    [IsActive]       BIT            CONSTRAINT [DF_AppUsers_Active] DEFAULT ((1)) NOT NULL,
    [CreatedUtc]     DATETIME2 (7)  NOT NULL,
    [CreatedBy]      NVARCHAR (100) NULL,
    [LastLoginUtc]   DATETIME2 (7)  NULL,
    [FailedLogins]   INT            CONSTRAINT [DF_AppUsers_Failed] DEFAULT ((0)) NOT NULL,
    [LockedUntilUtc] DATETIME2 (7)  NULL,
    [SecurityStamp]  NVARCHAR (64)  NULL,
    CONSTRAINT [PK_AppUsers] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_AppUsers_UserName]
    ON [rpt].[AppUsers]([UserName] ASC);


GO

