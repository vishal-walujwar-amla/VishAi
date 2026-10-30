CREATE TABLE [rpt].[DbaDigest] (
    [Id]          INT             IDENTITY (1, 1) NOT NULL,
    [Name]        NVARCHAR (100)  NOT NULL,
    [Enabled]     BIT             NOT NULL,
    [Frequency]   NVARCHAR (10)   NOT NULL,
    [LocalTime]   NVARCHAR (5)    NOT NULL,
    [DayOfWeek]   NVARCHAR (10)   NULL,
    [TimeZoneId]  NVARCHAR (100)  NULL,
    [ChannelId]   INT             NOT NULL,
    [Recipients]  NVARCHAR (1000) NOT NULL,
    [Environment] NVARCHAR (30)   NULL,
    [LastSentUtc] DATETIME2 (7)   NULL,
    [LastDueUtc]  DATETIME2 (7)   NULL,
    [CreatedBy]   NVARCHAR (100)  NULL,
    [CreatedUtc]  DATETIME2 (7)   NOT NULL,
    CONSTRAINT [PK_DbaDigest] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

