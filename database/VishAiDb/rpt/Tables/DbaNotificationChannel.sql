CREATE TABLE [rpt].[DbaNotificationChannel] (
    [Id]              INT            IDENTITY (1, 1) NOT NULL,
    [Kind]            NVARCHAR (20)  NOT NULL,
    [Name]            NVARCHAR (120) NOT NULL,
    [Enabled]         BIT            NOT NULL,
    [ConfigJson]      NVARCHAR (MAX) NOT NULL,
    [SecretProtected] NVARCHAR (MAX) NULL,
    [UpdatedUtc]      DATETIME2 (7)  NOT NULL,
    [UpdatedBy]       NVARCHAR (100) NULL,
    [LastTestUtc]     DATETIME2 (7)  NULL,
    [LastTestResult]  NVARCHAR (500) NULL,
    CONSTRAINT [PK_DbaNotificationChannel] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

