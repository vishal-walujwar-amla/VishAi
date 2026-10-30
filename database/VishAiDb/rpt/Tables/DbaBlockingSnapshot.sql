CREATE TABLE [rpt].[DbaBlockingSnapshot] (
    [Id]                  BIGINT         IDENTITY (1, 1) NOT NULL,
    [TargetId]            INT            NOT NULL,
    [CollectedUtc]        DATETIME2 (7)  NOT NULL,
    [HeadSessionId]       INT            NOT NULL,
    [HeadLogin]           NVARCHAR (128) NULL,
    [HeadHost]            NVARCHAR (128) NULL,
    [HeadProgram]         NVARCHAR (256) NULL,
    [HeadDatabase]        NVARCHAR (128) NULL,
    [HeadStatus]          NVARCHAR (30)  NULL,
    [HeadOpenTranSeconds] INT            NULL,
    [HeadStatement]       NVARCHAR (600) NULL,
    [BlockedCount]        INT            NOT NULL,
    [MaxWaitSeconds]      INT            NOT NULL,
    [TotalWaitSeconds]    BIGINT         NOT NULL,
    [WaitTypes]           NVARCHAR (300) NULL,
    [WaitResources]       NVARCHAR (600) NULL,
    [ChainJson]           NVARCHAR (MAX) NULL,
    CONSTRAINT [PK_DbaBlockingSnapshot] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_DbaBlockingSnapshot]
    ON [rpt].[DbaBlockingSnapshot]([TargetId] ASC, [CollectedUtc] DESC);


GO

