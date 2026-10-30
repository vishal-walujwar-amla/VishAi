CREATE TABLE [rpt].[ProfilerEvents] (
    [Id]                 BIGINT          IDENTITY (1, 1) NOT NULL,
    [SessionId]          BIGINT          NOT NULL,
    [Seq]                BIGINT          NOT NULL,
    [Utc]                DATETIME2 (7)   NOT NULL,
    [Kind]               NVARCHAR (40)   NOT NULL,
    [Activity]           NVARCHAR (40)   NULL,
    [ActivitySeq]        INT             NOT NULL,
    [Spid]               INT             NOT NULL,
    [ObjectId]           INT             NULL,
    [ObjectName]         NVARCHAR (260)  NULL,
    [DurationUs]         BIGINT          NULL,
    [CpuUs]              BIGINT          NULL,
    [Reads]              BIGINT          NULL,
    [Writes]             BIGINT          NULL,
    [Rows]               BIGINT          NULL,
    [Result]             NVARCHAR (20)   NULL,
    [ErrorNumber]        INT             NULL,
    [Severity]           INT             NULL,
    [Message]            NVARCHAR (2000) NULL,
    [Statement]          NVARCHAR (4000) NULL,
    [StatementProtected] NVARCHAR (MAX)  NULL,
    [Line]               INT             NULL,
    [OffsetStart]        INT             NULL,
    [OffsetEnd]          INT             NULL,
    [App]                NVARCHAR (256)  NULL,
    [Login]              NVARCHAR (256)  NULL,
    [Host]               NVARCHAR (256)  NULL,
    [QueryHash]          NVARCHAR (40)   NULL,
    [PlanHandle]         NVARCHAR (140)  NULL,
    [Tag]                NVARCHAR (400)  NULL,
    CONSTRAINT [PK_ProfilerEvents] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_ProfilerEvents_Activity]
    ON [rpt].[ProfilerEvents]([SessionId] ASC, [Activity] ASC);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_ProfilerEvents]
    ON [rpt].[ProfilerEvents]([SessionId] ASC, [Seq] ASC);


GO

