CREATE TABLE [rpt].[DataQualityRules] (
    [Id]             INT             IDENTITY (1, 1) NOT NULL,
    [TargetId]       INT             NOT NULL,
    [DatabaseName]   NVARCHAR (128)  NULL,
    [Name]           NVARCHAR (150)  NOT NULL,
    [Description]    NVARCHAR (500)  NULL,
    [Sql]            NVARCHAR (MAX)  NOT NULL,
    [Severity]       NVARCHAR (10)   NOT NULL,
    [MaxViolations]  BIGINT          CONSTRAINT [DF_DQRules_Max] DEFAULT ((0)) NOT NULL,
    [Enabled]        BIT             CONSTRAINT [DF_DQRules_Enabled] DEFAULT ((1)) NOT NULL,
    [CreatedBy]      NVARCHAR (100)  NULL,
    [CreatedUtc]     DATETIME2 (7)   NOT NULL,
    [LastRunUtc]     DATETIME2 (7)   NULL,
    [LastViolations] BIGINT          NULL,
    [LastError]      NVARCHAR (1000) NULL,
    CONSTRAINT [PK_DataQualityRules] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_DQRules_Target]
    ON [rpt].[DataQualityRules]([TargetId] ASC, [DatabaseName] ASC);


GO

