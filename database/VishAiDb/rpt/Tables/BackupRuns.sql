CREATE TABLE [rpt].[BackupRuns] (
    [Id]                BIGINT         IDENTITY (1, 1) NOT NULL,
    [JobId]             INT            NOT NULL,
    [StartedUtc]        DATETIME2 (7)  NOT NULL,
    [DurationMs]        INT            NOT NULL,
    [Status]            NVARCHAR (20)  NOT NULL,
    [BlobName]          NVARCHAR (500) NULL,
    [SizeBytes]         BIGINT         NULL,
    [TriggeredBy]       NVARCHAR (100) NULL,
    [Error]             NVARCHAR (MAX) NULL,
    [DatabaseName]      NVARCHAR (128) NULL,
    [DatabaseSizeBytes] BIGINT         NULL,
    [HangfireJobId]     NVARCHAR (30)  NULL,
    [Phase]             NVARCHAR (150) NULL,
    [EstimatedMs]       BIGINT         NULL,
    CONSTRAINT [PK_BackupRuns] PRIMARY KEY CLUSTERED ([Id] ASC),
    CONSTRAINT [FK_BackupRuns_BackupJobs] FOREIGN KEY ([JobId]) REFERENCES [rpt].[BackupJobs] ([Id]) ON DELETE CASCADE
);


GO

CREATE NONCLUSTERED INDEX [IX_BackupRuns_Job_Started]
    ON [rpt].[BackupRuns]([JobId] ASC, [StartedUtc] DESC);


GO

