CREATE TABLE [rpt].[ProfilerCalls] (
    [Id]             BIGINT          IDENTITY (1, 1) NOT NULL,
    [SessionId]      BIGINT          NOT NULL,
    [Utc]            DATETIME2 (7)   NOT NULL,
    [Source]         NVARCHAR (20)   NOT NULL,
    [SchemaName]     NVARCHAR (128)  NULL,
    [ProcName]       NVARCHAR (128)  NULL,
    [ObjectId]       INT             NULL,
    [Entity]         NVARCHAR (128)  NULL,
    [Operation]      NVARCHAR (128)  NULL,
    [EntityBasis]    NVARCHAR (100)  NULL,
    [Correlation]    NVARCHAR (100)  NULL,
    [DurationUs]     BIGINT          NULL,
    [CpuUs]          BIGINT          NULL,
    [Reads]          BIGINT          NULL,
    [Writes]         BIGINT          NULL,
    [Rows]           BIGINT          NULL,
    [MetricBasis]    NVARCHAR (150)  NOT NULL,
    [Status]         NVARCHAR (20)   NOT NULL,
    [ErrorSummary]   NVARCHAR (1000) NULL,
    [App]            NVARCHAR (256)  NULL,
    [Login]          NVARCHAR (256)  NULL,
    [Spid]           INT             NOT NULL,
    [Activity]       NVARCHAR (40)   NULL,
    [NestedCalls]    INT             NOT NULL,
    [Statements]     INT             NOT NULL,
    [Fingerprint]    NVARCHAR (40)   NULL,
    [ParamsRedacted] NVARCHAR (4000) NULL,
    [DetailJson]     NVARCHAR (MAX)  NULL,
    [Path]           NVARCHAR (1000) NULL,
    CONSTRAINT [PK_ProfilerCalls] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_ProfilerCalls_Activity]
    ON [rpt].[ProfilerCalls]([SessionId] ASC, [Activity] ASC);


GO

CREATE NONCLUSTERED INDEX [IX_ProfilerCalls_Session]
    ON [rpt].[ProfilerCalls]([SessionId] ASC, [Utc] ASC);


GO

