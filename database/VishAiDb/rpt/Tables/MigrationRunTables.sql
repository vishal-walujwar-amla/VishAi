CREATE TABLE [rpt].[MigrationRunTables] (
    [Id]           INT              IDENTITY (1, 1) NOT NULL,
    [RunId]        UNIQUEIDENTIFIER NOT NULL,
    [TableName]    NVARCHAR (260)   NOT NULL,
    [State]        NVARCHAR (12)    NULL,
    [RowsRead]     BIGINT           CONSTRAINT [DF_MRT_Read] DEFAULT ((0)) NOT NULL,
    [RowsInserted] BIGINT           CONSTRAINT [DF_MRT_Ins] DEFAULT ((0)) NOT NULL,
    [RowsUpdated]  BIGINT           CONSTRAINT [DF_MRT_Upd] DEFAULT ((0)) NOT NULL,
    [RowsSkipped]  BIGINT           CONSTRAINT [DF_MRT_Skip] DEFAULT ((0)) NOT NULL,
    [RowsDeleted]  BIGINT           CONSTRAINT [DF_MRT_Del] DEFAULT ((0)) NOT NULL,
    [Batches]      INT              CONSTRAINT [DF_MRT_Batches] DEFAULT ((0)) NOT NULL,
    [Retries]      INT              CONSTRAINT [DF_MRT_Retries] DEFAULT ((0)) NOT NULL,
    [LastKeyJson]  NVARCHAR (2000)  NULL,
    [UpperBound]   NVARCHAR (200)   NULL,
    [LowerBound]   NVARCHAR (200)   NULL,
    [TotalRows]    BIGINT           NULL,
    [BatchSize]    INT              CONSTRAINT [DF_MRT_Size] DEFAULT ((0)) NOT NULL,
    [Error]        NVARCHAR (2000)  NULL,
    [StartedUtc]   DATETIME2 (7)    NULL,
    [FinishedUtc]  DATETIME2 (7)    NULL,
    CONSTRAINT [PK_MigrationRunTables] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_MigrationRunTables_Run]
    ON [rpt].[MigrationRunTables]([RunId] ASC, [TableName] ASC);


GO

