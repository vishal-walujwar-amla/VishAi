CREATE TABLE [rpt].[DbaBaseline] (
    [Id]          BIGINT         IDENTITY (1, 1) NOT NULL,
    [TargetId]    INT            NOT NULL,
    [Metric]      NVARCHAR (60)  NOT NULL,
    [Scope]       NVARCHAR (200) NOT NULL,
    [Kind]        NVARCHAR (12)  NOT NULL,
    [Bucket]      INT            NOT NULL,
    [N]           INT            NOT NULL,
    [P50]         FLOAT (53)     NOT NULL,
    [P90]         FLOAT (53)     NOT NULL,
    [P95]         FLOAT (53)     NOT NULL,
    [Mad]         FLOAT (53)     NOT NULL,
    [ComputedUtc] DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_DbaBaseline] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_DbaBaseline]
    ON [rpt].[DbaBaseline]([TargetId] ASC, [Metric] ASC, [Scope] ASC, [Bucket] ASC);


GO

