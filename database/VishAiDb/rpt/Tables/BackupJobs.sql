CREATE TABLE [rpt].[BackupJobs] (
    [Id]               INT             IDENTITY (1, 1) NOT NULL,
    [Name]             NVARCHAR (150)  NOT NULL,
    [TargetDatabaseId] INT             NOT NULL,
    [Mode]             NVARCHAR (30)   NOT NULL,
    [BlobFolder]       NVARCHAR (200)  NULL,
    [CronExpression]   NVARCHAR (100)  NOT NULL,
    [TimeZoneId]       NVARCHAR (100)  NOT NULL,
    [Recipients]       NVARCHAR (2000) NOT NULL,
    [Cc]               NVARCHAR (2000) NULL,
    [Subject]          NVARCHAR (300)  NOT NULL,
    [TimeoutMinutes]   INT             CONSTRAINT [DF_BackupJobs_Tmo] DEFAULT ((240)) NOT NULL,
    [IsEnabled]        BIT             CONSTRAINT [DF_BackupJobs_On] DEFAULT ((1)) NOT NULL,
    [LastRunUtc]       DATETIME2 (7)   NULL,
    [LastStatus]       NVARCHAR (20)   NULL,
    [CreatedUtc]       DATETIME2 (7)   CONSTRAINT [DF_BackupJobs_Created] DEFAULT (sysutcdatetime()) NOT NULL,
    [UpdatedUtc]       DATETIME2 (7)   CONSTRAINT [DF_BackupJobs_Updated] DEFAULT (sysutcdatetime()) NOT NULL,
    [StorageAccountId] INT             NULL,
    [DatabaseName]     NVARCHAR (128)  NULL,
    [IsOneTime]        BIT             CONSTRAINT [DF_BackupJobs_OneTime] DEFAULT ((0)) NOT NULL,
    CONSTRAINT [PK_BackupJobs] PRIMARY KEY CLUSTERED ([Id] ASC),
    CONSTRAINT [FK_BackupJobs_StorageAccounts] FOREIGN KEY ([StorageAccountId]) REFERENCES [rpt].[BackupStorageAccounts] ([Id]),
    CONSTRAINT [FK_BackupJobs_TargetDatabases] FOREIGN KEY ([TargetDatabaseId]) REFERENCES [rpt].[TargetDatabases] ([Id])
);


GO

