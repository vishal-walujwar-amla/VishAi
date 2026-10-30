CREATE TABLE [rpt].[TargetDatabases] (
    [Id]                        INT            IDENTITY (1, 1) NOT NULL,
    [Name]                      NVARCHAR (100) NOT NULL,
    [Description]               NVARCHAR (500) NULL,
    [ConnectionStringProtected] NVARCHAR (MAX) NOT NULL,
    [IsActive]                  BIT            CONSTRAINT [DF_TargetDatabases_IsActive] DEFAULT ((1)) NOT NULL,
    [CreatedUtc]                DATETIME2 (7)  CONSTRAINT [DF_TargetDatabases_Created] DEFAULT (sysutcdatetime()) NOT NULL,
    [MonitorEnabled]            BIT            CONSTRAINT [DF_TargetDatabases_MonEnabled] DEFAULT ((0)) NOT NULL,
    [MonitorGroup]              NVARCHAR (50)  NULL,
    [LastCheckUtc]              DATETIME2 (7)  NULL,
    [LastCheckOk]               BIT            NULL,
    [LastCheckMs]               INT            NULL,
    [LastCheckMessage]          NVARCHAR (500) NULL,
    [AllowChanges]              BIT            CONSTRAINT [DF_TargetDatabases_AllowChanges] DEFAULT ((0)) NOT NULL,
    CONSTRAINT [PK_TargetDatabases] PRIMARY KEY CLUSTERED ([Id] ASC),
    CONSTRAINT [UQ_TargetDatabases_Name] UNIQUE NONCLUSTERED ([Name] ASC)
);


GO

