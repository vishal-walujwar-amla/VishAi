CREATE TABLE [rpt].[ProfilerDeployments] (
    [Id]               BIGINT          IDENTITY (1, 1) NOT NULL,
    [FixId]            BIGINT          NOT NULL,
    [CandidateId]      BIGINT          NOT NULL,
    [Kind]             NVARCHAR (20)   NOT NULL,
    [TargetId]         INT             NOT NULL,
    [DatabaseName]     NVARCHAR (128)  NOT NULL,
    [Environment]      NVARCHAR (20)   NOT NULL,
    [Utc]              DATETIME2 (7)   NOT NULL,
    [By]               NVARCHAR (100)  NULL,
    [HashBefore]       NVARCHAR (64)   NULL,
    [HashAfter]        NVARCHAR (64)   NULL,
    [DefinitionBefore] NVARCHAR (MAX)  NULL,
    [Outcome]          NVARCHAR (30)   NOT NULL,
    [Error]            NVARCHAR (2000) NULL,
    [Checks]           NVARCHAR (MAX)  NULL,
    [BackupName]       NVARCHAR (260)  NULL,
    CONSTRAINT [PK_ProfilerDeployments] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_ProfilerDeployments]
    ON [rpt].[ProfilerDeployments]([FixId] ASC);


GO

