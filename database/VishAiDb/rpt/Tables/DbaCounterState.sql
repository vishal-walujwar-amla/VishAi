CREATE TABLE [rpt].[DbaCounterState] (
    [TargetId]     INT            NOT NULL,
    [CollectedUtc] DATETIME2 (7)  NOT NULL,
    [SqlStartUtc]  DATETIME2 (7)  NULL,
    [Json]         NVARCHAR (MAX) NOT NULL,
    CONSTRAINT [PK_DbaCounterState] PRIMARY KEY CLUSTERED ([TargetId] ASC)
);


GO

