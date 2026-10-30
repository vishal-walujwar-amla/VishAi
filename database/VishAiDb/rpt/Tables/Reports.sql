CREATE TABLE [rpt].[Reports] (
    [Id]                    INT             IDENTITY (1, 1) NOT NULL,
    [Name]                  NVARCHAR (150)  NOT NULL,
    [TargetDatabaseId]      INT             NOT NULL,
    [SqlQuery]              NVARCHAR (MAX)  NOT NULL,
    [CronExpression]        NVARCHAR (100)  NOT NULL,
    [TimeZoneId]            NVARCHAR (100)  NOT NULL,
    [Recipients]            NVARCHAR (2000) NOT NULL,
    [Cc]                    NVARCHAR (2000) NULL,
    [Subject]               NVARCHAR (300)  NOT NULL,
    [BodyIntro]             NVARCHAR (MAX)  NULL,
    [IncludeHtmlTable]      BIT             CONSTRAINT [DF_Reports_Html] DEFAULT ((1)) NOT NULL,
    [AttachExcel]           BIT             CONSTRAINT [DF_Reports_Xlsx] DEFAULT ((1)) NOT NULL,
    [AttachCsv]             BIT             CONSTRAINT [DF_Reports_Csv] DEFAULT ((0)) NOT NULL,
    [SkipIfEmpty]           BIT             CONSTRAINT [DF_Reports_Skip] DEFAULT ((0)) NOT NULL,
    [CommandTimeoutSeconds] INT             CONSTRAINT [DF_Reports_Tmo] DEFAULT ((300)) NOT NULL,
    [IsEnabled]             BIT             CONSTRAINT [DF_Reports_On] DEFAULT ((1)) NOT NULL,
    [LastRunUtc]            DATETIME2 (7)   NULL,
    [LastStatus]            NVARCHAR (20)   NULL,
    [CreatedUtc]            DATETIME2 (7)   CONSTRAINT [DF_Reports_Created] DEFAULT (sysutcdatetime()) NOT NULL,
    [UpdatedUtc]            DATETIME2 (7)   CONSTRAINT [DF_Reports_Updated] DEFAULT (sysutcdatetime()) NOT NULL,
    CONSTRAINT [PK_Reports] PRIMARY KEY CLUSTERED ([Id] ASC),
    CONSTRAINT [FK_Reports_TargetDatabases] FOREIGN KEY ([TargetDatabaseId]) REFERENCES [rpt].[TargetDatabases] ([Id])
);


GO

