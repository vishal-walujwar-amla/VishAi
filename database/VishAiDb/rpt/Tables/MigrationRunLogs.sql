CREATE TABLE [rpt].[MigrationRunLogs] (
    [Id]        BIGINT           IDENTITY (1, 1) NOT NULL,
    [RunId]     UNIQUEIDENTIFIER NOT NULL,
    [AtUtc]     DATETIME2 (7)    NOT NULL,
    [Level]     NVARCHAR (10)    NULL,
    [TableName] NVARCHAR (260)   NULL,
    [Message]   NVARCHAR (2000)  NOT NULL,
    CONSTRAINT [PK_MigrationRunLogs] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_MigrationRunLogs_Run]
    ON [rpt].[MigrationRunLogs]([RunId] ASC, [Id] ASC);


GO

