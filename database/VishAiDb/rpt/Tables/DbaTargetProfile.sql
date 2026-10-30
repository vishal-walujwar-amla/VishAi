CREATE TABLE [rpt].[DbaTargetProfile] (
    [TargetId]           INT             NOT NULL,
    [MonitoringEnabled]  BIT             CONSTRAINT [DF_DbaTargetProfile_En] DEFAULT ((0)) NOT NULL,
    [Environment]        NVARCHAR (30)   CONSTRAINT [DF_DbaTargetProfile_Env] DEFAULT (N'Production') NOT NULL,
    [Customer]           NVARCHAR (150)  NULL,
    [Region]             NVARCHAR (100)  NULL,
    [Application]        NVARCHAR (150)  NULL,
    [ScheduleTimeZoneId] NVARCHAR (100)  NULL,
    [ServerTimeZoneId]   NVARCHAR (100)  NULL,
    [DeploymentOverride] NVARCHAR (30)   NULL,
    [IncludeDatabases]   NVARCHAR (2000) NULL,
    [ExcludeDatabases]   NVARCHAR (2000) NULL,
    [Notes]              NVARCHAR (1000) NULL,
    [UpdatedUtc]         DATETIME2 (7)   NOT NULL,
    [UpdatedBy]          NVARCHAR (100)  NULL,
    [CollectorPool]      NVARCHAR (60)   CONSTRAINT [DF_DbaTargetProfile_Pool] DEFAULT (N'default') NOT NULL,
    CONSTRAINT [PK_DbaTargetProfile] PRIMARY KEY CLUSTERED ([TargetId] ASC)
);


GO

