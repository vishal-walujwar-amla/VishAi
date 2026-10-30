CREATE TABLE [rpt].[ReportRuns] (
    [Id]           BIGINT         IDENTITY (1, 1) NOT NULL,
    [ReportId]     INT            NOT NULL,
    [StartedUtc]   DATETIME2 (7)  NOT NULL,
    [DurationMs]   INT            NOT NULL,
    [RowsReturned] INT            NOT NULL,
    [Status]       NVARCHAR (20)  NOT NULL,
    [TriggeredBy]  NVARCHAR (100) NULL,
    [Error]        NVARCHAR (MAX) NULL,
    CONSTRAINT [PK_ReportRuns] PRIMARY KEY CLUSTERED ([Id] ASC),
    CONSTRAINT [FK_ReportRuns_Reports] FOREIGN KEY ([ReportId]) REFERENCES [rpt].[Reports] ([Id]) ON DELETE CASCADE
);


GO

CREATE NONCLUSTERED INDEX [IX_ReportRuns_Report_Started]
    ON [rpt].[ReportRuns]([ReportId] ASC, [StartedUtc] DESC);


GO

