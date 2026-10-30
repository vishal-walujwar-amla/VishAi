CREATE TABLE [rpt].[DbaRoutingRule] (
    [Id]                   INT             IDENTITY (1, 1) NOT NULL,
    [Name]                 NVARCHAR (120)  NOT NULL,
    [Enabled]              BIT             NOT NULL,
    [Priority]             INT             NOT NULL,
    [MinSeverity]          NVARCHAR (12)   NOT NULL,
    [Environment]          NVARCHAR (30)   NULL,
    [TargetId]             INT             NULL,
    [DatabasePattern]      NVARCHAR (200)  NULL,
    [RuleIdPattern]        NVARCHAR (100)  NULL,
    [ChannelId]            INT             NOT NULL,
    [Recipients]           NVARCHAR (1000) NOT NULL,
    [SendRecovery]         BIT             NOT NULL,
    [ReminderMinutes]      INT             NOT NULL,
    [EscalateAfterMinutes] INT             NOT NULL,
    [EscalationRecipients] NVARCHAR (1000) NULL,
    CONSTRAINT [PK_DbaRoutingRule] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

