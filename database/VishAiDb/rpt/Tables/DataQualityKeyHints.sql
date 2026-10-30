CREATE TABLE [rpt].[DataQualityKeyHints] (
    [Id]           INT            IDENTITY (1, 1) NOT NULL,
    [TargetId]     INT            NOT NULL,
    [DatabaseName] NVARCHAR (128) NULL,
    [TableName]    NVARCHAR (300) NOT NULL,
    [ColumnName]   NVARCHAR (128) NULL,
    [Mode]         NVARCHAR (10)  NOT NULL,
    [KeyColumns]   NVARCHAR (600) NULL,
    [Note]         NVARCHAR (500) NULL,
    [CreatedBy]    NVARCHAR (100) NULL,
    [CreatedUtc]   DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_DataQualityKeyHints] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

