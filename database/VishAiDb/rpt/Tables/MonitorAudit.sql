CREATE TABLE [rpt].[MonitorAudit] (
    [Id]           BIGINT         IDENTITY (1, 1) NOT NULL,
    [WhenUtc]      DATETIME2 (7)  CONSTRAINT [DF_MonitorAudit_When] DEFAULT (sysutcdatetime()) NOT NULL,
    [UserName]     NVARCHAR (100) NULL,
    [TargetId]     INT            NULL,
    [TargetName]   NVARCHAR (100) NULL,
    [DatabaseName] NVARCHAR (128) NULL,
    [Action]       NVARCHAR (30)  NOT NULL,
    [Statement]    NVARCHAR (MAX) NULL,
    [Success]      BIT            NOT NULL,
    [DurationMs]   INT            NOT NULL,
    [Detail]       NVARCHAR (MAX) NULL,
    CONSTRAINT [PK_MonitorAudit] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_MonitorAudit_When]
    ON [rpt].[MonitorAudit]([WhenUtc] DESC);


GO

