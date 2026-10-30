CREATE TABLE [rpt].[DbaTargetInfo] (
    [TargetId]                 INT             NOT NULL,
    [PlatformClass]            NVARCHAR (30)   NOT NULL,
    [EngineEdition]            INT             NULL,
    [Edition]                  NVARCHAR (200)  NULL,
    [ProductVersion]           NVARCHAR (64)   NULL,
    [ProductMajor]             INT             NULL,
    [CompatibilityLevel]       INT             NULL,
    [ServiceTier]              NVARCHAR (100)  NULL,
    [ServiceObjective]         NVARCHAR (100)  NULL,
    [ElasticPool]              NVARCHAR (200)  NULL,
    [CpuCount]                 INT             NULL,
    [SchedulerCount]           INT             NULL,
    [NumaNodes]                INT             NULL,
    [MemoryMb]                 BIGINT          NULL,
    [MachineName]              NVARCHAR (256)  NULL,
    [ServerName]               NVARCHAR (256)  NULL,
    [IsHadrEnabled]            BIT             NULL,
    [ServerLocalTime]          DATETIME2 (7)   NULL,
    [ServerUtcOffsetMinutes]   INT             NULL,
    [ServerTimeZoneDiscovered] NVARCHAR (100)  NULL,
    [SqlStartTimeUtc]          DATETIME2 (7)   NULL,
    [DiscoveredUtc]            DATETIME2 (7)   NOT NULL,
    [Error]                    NVARCHAR (1000) NULL,
    [ConnectedDatabase]        NVARCHAR (128)  NULL,
    CONSTRAINT [PK_DbaTargetInfo] PRIMARY KEY CLUSTERED ([TargetId] ASC)
);


GO

