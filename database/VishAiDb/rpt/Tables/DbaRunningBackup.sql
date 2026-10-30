CREATE TABLE [rpt].[DbaRunningBackup] (
    [Id]              BIGINT         IDENTITY (1, 1) NOT NULL,
    [TargetId]        INT            NOT NULL,
    [DatabaseName]    NVARCHAR (128) NOT NULL,
    [Command]         NVARCHAR (60)  NOT NULL,
    [StartUtc]        DATETIME2 (7)  NOT NULL,
    [PercentComplete] FLOAT (53)     NOT NULL,
    [ObservedUtc]     DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_DbaRunningBackup] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_DbaRunningBackup]
    ON [rpt].[DbaRunningBackup]([TargetId] ASC);


GO

