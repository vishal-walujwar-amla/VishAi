CREATE TABLE [rpt].[EtlCsvImports] (
    [Id]               INT            IDENTITY (1, 1) NOT NULL,
    [FileName]         NVARCHAR (260) NOT NULL,
    [FileBytes]        BIGINT         NOT NULL,
    [FileSha256]       NVARCHAR (64)  NOT NULL,
    [Destination]      NVARCHAR (400) NOT NULL,
    [TableName]        NVARCHAR (260) NOT NULL,
    [State]            NVARCHAR (12)  NOT NULL,
    [TotalRows]        BIGINT         NOT NULL,
    [ValidRows]        BIGINT         NOT NULL,
    [RejectedRows]     BIGINT         NOT NULL,
    [InsertedRows]     BIGINT         NOT NULL,
    [FailedRows]       BIGINT         NOT NULL,
    [DestinationCount] BIGINT         NULL,
    [DurationMs]       INT            NOT NULL,
    [SecurityResult]   NVARCHAR (400) NOT NULL,
    [ResultJson]       NVARCHAR (MAX) NULL,
    [TempPath]         NVARCHAR (500) NULL,
    [ImportedBy]       NVARCHAR (100) NULL,
    [CreatedUtc]       DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_EtlCsvImports] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

