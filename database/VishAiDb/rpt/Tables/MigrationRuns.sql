CREATE TABLE [rpt].[MigrationRuns] (
    [Id]              UNIQUEIDENTIFIER NOT NULL,
    [PlanName]        NVARCHAR (100)   NULL,
    [PlanJson]        NVARCHAR (MAX)   NOT NULL,
    [PlanHash]        NVARCHAR (40)    NULL,
    [Mode]            NVARCHAR (10)    NULL,
    [DryRun]          BIT              CONSTRAINT [DF_MigrationRuns_DryRun] DEFAULT ((0)) NOT NULL,
    [State]           NVARCHAR (20)    NULL,
    [CreatedBy]       NVARCHAR (100)   NULL,
    [CreatedUtc]      DATETIME2 (7)    NOT NULL,
    [ApprovedBy]      NVARCHAR (100)   NULL,
    [ApprovedUtc]     DATETIME2 (7)    NULL,
    [ApprovedHash]    NVARCHAR (40)    NULL,
    [AllowDeletes]    BIT              CONSTRAINT [DF_MigrationRuns_AllowDeletes] DEFAULT ((0)) NOT NULL,
    [StartedUtc]      DATETIME2 (7)    NULL,
    [FinishedUtc]     DATETIME2 (7)    NULL,
    [CancelRequested] BIT              CONSTRAINT [DF_MigrationRuns_Cancel] DEFAULT ((0)) NOT NULL,
    [Error]           NVARCHAR (2000)  NULL,
    [ReportJson]      NVARCHAR (MAX)   NULL,
    [PreflightJson]   NVARCHAR (MAX)   NULL,
    [ScriptDir]       NVARCHAR (500)   NULL,
    [JobId]           NVARCHAR (60)    NULL,
    CONSTRAINT [PK_MigrationRuns] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_MigrationRuns_CreatedUtc]
    ON [rpt].[MigrationRuns]([CreatedUtc] ASC);


GO

