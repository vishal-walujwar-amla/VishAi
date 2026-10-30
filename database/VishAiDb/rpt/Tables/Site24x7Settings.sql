CREATE TABLE [rpt].[Site24x7Settings] (
    [Id]                    INT            NOT NULL,
    [DataCenter]            NVARCHAR (10)  NOT NULL,
    [ClientId]              NVARCHAR (200) NULL,
    [ClientSecretProtected] NVARCHAR (MAX) NULL,
    [RefreshTokenProtected] NVARCHAR (MAX) NULL,
    [Enabled]               BIT            NOT NULL,
    [PollMinutes]           INT            NOT NULL,
    [Period]                INT            NOT NULL,
    [ReportEmails]          NVARCHAR (500) NULL,
    [EmailDaily]            BIT            NOT NULL,
    [UpdatedUtc]            DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_Site24x7Settings] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

