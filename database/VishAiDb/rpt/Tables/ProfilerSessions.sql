CREATE TABLE [rpt].[ProfilerSessions] (
    [Id]             BIGINT          IDENTITY (1, 1) NOT NULL,
    [TargetId]       INT             NOT NULL,
    [Name]           NVARCHAR (150)  NOT NULL,
    [XeName]         NVARCHAR (128)  NOT NULL,
    [Mode]           NVARCHAR (20)   NOT NULL,
    [Scope]          NVARCHAR (MAX)  NOT NULL,
    [Platform]       NVARCHAR (40)   NULL,
    [XeScope]        NVARCHAR (10)   NULL,
    [State]          NVARCHAR (20)   NOT NULL,
    [CreatedUtc]     DATETIME2 (7)   NOT NULL,
    [StartedUtc]     DATETIME2 (7)   NULL,
    [EndsUtc]        DATETIME2 (7)   NULL,
    [StoppedUtc]     DATETIME2 (7)   NULL,
    [LastPollUtc]    DATETIME2 (7)   NULL,
    [LastSeq]        BIGINT          NOT NULL,
    [EventsRead]     INT             NOT NULL,
    [EventsKept]     INT             NOT NULL,
    [EventsExcluded] INT             NOT NULL,
    [Dropped]        BIGINT          NOT NULL,
    [Lost]           BIGINT          NOT NULL,
    [Truncated]      BIT             NOT NULL,
    [MaxEvents]      INT             NOT NULL,
    [Saved]          BIT             NOT NULL,
    [Error]          NVARCHAR (2000) NULL,
    [CreatedBy]      NVARCHAR (100)  NULL,
    [StoppedBy]      NVARCHAR (100)  NULL,
    [StopReason]     NVARCHAR (300)  NULL,
    [LeaseOwner]     NVARCHAR (150)  NULL,
    [LeaseUntilUtc]  DATETIME2 (7)   NULL,
    [DdlText]        NVARCHAR (MAX)  NULL,
    CONSTRAINT [PK_ProfilerSessions] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_ProfilerSessions_Xe]
    ON [rpt].[ProfilerSessions]([XeName] ASC);


GO

CREATE NONCLUSTERED INDEX [IX_ProfilerSessions_State]
    ON [rpt].[ProfilerSessions]([State] ASC);


GO

