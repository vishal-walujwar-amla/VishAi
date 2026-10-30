CREATE TABLE [rpt].[EtlKeyProfiles] (
    [Id]         INT             IDENTITY (1, 1) NOT NULL,
    [Scope]      NVARCHAR (256)  NOT NULL,
    [TableName]  NVARCHAR (260)  NOT NULL,
    [Columns]    NVARCHAR (1000) NOT NULL,
    [DecidedBy]  NVARCHAR (100)  NULL,
    [DecidedUtc] DATETIME2 (7)   NOT NULL,
    CONSTRAINT [PK_EtlKeyProfiles] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_EtlKeyProfiles]
    ON [rpt].[EtlKeyProfiles]([Scope] ASC, [TableName] ASC);


GO

