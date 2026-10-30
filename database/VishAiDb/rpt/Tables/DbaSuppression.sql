CREATE TABLE [rpt].[DbaSuppression] (
    [Id]           INT            IDENTITY (1, 1) NOT NULL,
    [TargetId]     INT            NULL,
    [DatabaseName] NVARCHAR (128) NULL,
    [RuleId]       NVARCHAR (60)  NULL,
    [UntilUtc]     DATETIME2 (7)  NOT NULL,
    [Reason]       NVARCHAR (500) NOT NULL,
    [CreatedBy]    NVARCHAR (100) NULL,
    [CreatedUtc]   DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_DbaSuppression] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

