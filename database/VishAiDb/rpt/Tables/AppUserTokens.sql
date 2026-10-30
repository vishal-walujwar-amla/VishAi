CREATE TABLE [rpt].[AppUserTokens] (
    [Id]         BIGINT        IDENTITY (1, 1) NOT NULL,
    [UserId]     INT           NOT NULL,
    [TokenHash]  NVARCHAR (64) NOT NULL,
    [Purpose]    NVARCHAR (10) NOT NULL,
    [CreatedUtc] DATETIME2 (7) NOT NULL,
    [ExpiresUtc] DATETIME2 (7) NOT NULL,
    [UsedUtc]    DATETIME2 (7) NULL,
    CONSTRAINT [PK_AppUserTokens] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_AppUserTokens_Hash]
    ON [rpt].[AppUserTokens]([TokenHash] ASC);


GO

CREATE NONCLUSTERED INDEX [IX_AppUserTokens_User]
    ON [rpt].[AppUserTokens]([UserId] ASC);


GO

