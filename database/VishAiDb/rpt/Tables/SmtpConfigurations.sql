CREATE TABLE [rpt].[SmtpConfigurations] (
    [Id]                       INT             NOT NULL,
    [Host]                     NVARCHAR (255)  NOT NULL,
    [Port]                     INT             NOT NULL,
    [Security]                 NVARCHAR (30)   NOT NULL,
    [Username]                 NVARCHAR (255)  NULL,
    [PasswordProtected]        NVARCHAR (4000) NULL,
    [FromAddress]              NVARCHAR (320)  NOT NULL,
    [FromName]                 NVARCHAR (200)  NOT NULL,
    [UpdatedUtc]               DATETIME2 (7)   NOT NULL,
    [Provider]                 NVARCHAR (20)   CONSTRAINT [DF_SmtpConfigurations_Provider] DEFAULT ('Smtp') NOT NULL,
    [FailureNotificationEmail] NVARCHAR (320)  NULL,
    CONSTRAINT [PK_SmtpConfigurations] PRIMARY KEY CLUSTERED ([Id] ASC),
    CONSTRAINT [CK_SmtpConfigurations_Singleton] CHECK ([Id]=(1))
);


GO

