CREATE TABLE [rpt].[DbaMaintenanceWindow] (
    [Id]               INT            IDENTITY (1, 1) NOT NULL,
    [Name]             NVARCHAR (150) NOT NULL,
    [Enabled]          BIT            NOT NULL,
    [Scope]            NVARCHAR (20)  NOT NULL,
    [ScopeKey]         NVARCHAR (200) NULL,
    [Kind]             NVARCHAR (10)  NOT NULL,
    [StartUtc]         DATETIME2 (7)  NULL,
    [EndUtc]           DATETIME2 (7)  NULL,
    [WeeklyDays]       NVARCHAR (40)  NULL,
    [WeeklyStartLocal] NVARCHAR (10)  NULL,
    [DurationMinutes]  INT            NULL,
    [TimeZoneId]       NVARCHAR (100) NULL,
    [Reason]           NVARCHAR (500) NULL,
    [CreatedBy]        NVARCHAR (100) NULL,
    [CreatedUtc]       DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_DbaMaintenanceWindow] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

