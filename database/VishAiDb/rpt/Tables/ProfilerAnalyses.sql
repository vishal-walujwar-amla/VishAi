CREATE TABLE [rpt].[ProfilerAnalyses] (
    [Id]             BIGINT         IDENTITY (1, 1) NOT NULL,
    [TargetId]       INT            NOT NULL,
    [SchemaName]     NVARCHAR (128) NOT NULL,
    [ProcName]       NVARCHAR (128) NOT NULL,
    [DefinitionHash] NVARCHAR (64)  NULL,
    [EngineVersion]  NVARCHAR (20)  NOT NULL,
    [Utc]            DATETIME2 (7)  NOT NULL,
    [By]             NVARCHAR (100) NULL,
    [SessionId]      BIGINT         NULL,
    [Unsupported]    NVARCHAR (500) NULL,
    [Summary]        NVARCHAR (MAX) NOT NULL,
    CONSTRAINT [PK_ProfilerAnalyses] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

