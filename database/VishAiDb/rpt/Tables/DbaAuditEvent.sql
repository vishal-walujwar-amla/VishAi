CREATE TABLE [rpt].[DbaAuditEvent] (
    [Id]       BIGINT          IDENTITY (1, 1) NOT NULL,
    [AtUtc]    DATETIME2 (7)   NOT NULL,
    [UserName] NVARCHAR (100)  NULL,
    [Action]   NVARCHAR (80)   NOT NULL,
    [Entity]   NVARCHAR (60)   NULL,
    [EntityId] NVARCHAR (100)  NULL,
    [Detail]   NVARCHAR (2000) NULL,
    CONSTRAINT [PK_DbaAuditEvent] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_DbaAuditEvent]
    ON [rpt].[DbaAuditEvent]([AtUtc] DESC);


GO

