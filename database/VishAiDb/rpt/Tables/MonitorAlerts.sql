CREATE TABLE [rpt].[MonitorAlerts] (
    [Id]               BIGINT         IDENTITY (1, 1) NOT NULL,
    [TargetId]         INT            NOT NULL,
    [TargetName]       NVARCHAR (100) NOT NULL,
    [Kind]             NVARCHAR (30)  NOT NULL,
    [AlertKey]         NVARCHAR (200) NOT NULL,
    [Severity]         NVARCHAR (10)  NOT NULL,
    [Title]            NVARCHAR (300) NOT NULL,
    [Detail]           NVARCHAR (MAX) NULL,
    [Value]            FLOAT (53)     NULL,
    [OpenedUtc]        DATETIME2 (7)  NOT NULL,
    [LastSeenUtc]      DATETIME2 (7)  NOT NULL,
    [ClosedUtc]        DATETIME2 (7)  NULL,
    [Occurrences]      INT            CONSTRAINT [DF_MonitorAlerts_Occ] DEFAULT ((1)) NOT NULL,
    [AckedBy]          NVARCHAR (100) NULL,
    [AckedUtc]         DATETIME2 (7)  NULL,
    [Notified]         BIT            CONSTRAINT [DF_MonitorAlerts_Notified] DEFAULT ((0)) NOT NULL,
    [ResolvedNotified] BIT            CONSTRAINT [DF_MonitorAlerts_RNotified] DEFAULT ((0)) NOT NULL,
    [ClearedUtc]       DATETIME2 (7)  NULL,
    [ClearedBy]        NVARCHAR (100) NULL,
    [EvidenceJson]     NVARCHAR (MAX) NULL,
    CONSTRAINT [PK_MonitorAlerts] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_MonitorAlerts_Opened]
    ON [rpt].[MonitorAlerts]([OpenedUtc] DESC);


GO

CREATE NONCLUSTERED INDEX [IX_MonitorAlerts_Target_Kind]
    ON [rpt].[MonitorAlerts]([TargetId] ASC, [Kind] ASC, [AlertKey] ASC, [ClosedUtc] ASC);


GO

