CREATE TABLE [rpt].[ProfilerTestCases] (
    [Id]               BIGINT          IDENTITY (1, 1) NOT NULL,
    [FixId]            BIGINT          NOT NULL,
    [Name]             NVARCHAR (150)  NOT NULL,
    [ParamsJson]       NVARCHAR (MAX)  NOT NULL,
    [CheckQuery]       NVARCHAR (4000) NULL,
    [OrderSensitive]   BIT             NOT NULL,
    [RollbackAfterRun] BIT             NOT NULL,
    [Notes]            NVARCHAR (1000) NULL,
    [CreatedBy]        NVARCHAR (100)  NULL,
    [CreatedUtc]       DATETIME2 (7)   NOT NULL,
    CONSTRAINT [PK_ProfilerTestCases] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

