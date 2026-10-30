CREATE TABLE [rpt].[DbaWorker] (
    [WorkerId]      NVARCHAR (150) NOT NULL,
    [Role]          NVARCHAR (20)  NOT NULL,
    [Pools]         NVARCHAR (300) NOT NULL,
    [HostName]      NVARCHAR (150) NULL,
    [ProcessId]     INT            NULL,
    [Version]       NVARCHAR (40)  NULL,
    [StartedUtc]    DATETIME2 (7)  NOT NULL,
    [LastSeenUtc]   DATETIME2 (7)  NOT NULL,
    [RunsCompleted] BIGINT         CONSTRAINT [DF_DbaWorker_Runs] DEFAULT ((0)) NOT NULL,
    [LastError]     NVARCHAR (500) NULL,
    CONSTRAINT [PK_DbaWorker] PRIMARY KEY CLUSTERED ([WorkerId] ASC)
);


GO

