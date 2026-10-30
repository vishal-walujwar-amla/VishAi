CREATE TABLE [rpt].[EtlRelationships] (
    [Id]            INT             IDENTITY (1, 1) NOT NULL,
    [Scope]         NVARCHAR (256)  NOT NULL,
    [ChildTable]    NVARCHAR (260)  NOT NULL,
    [ChildColumns]  NVARCHAR (1000) NOT NULL,
    [ParentTable]   NVARCHAR (260)  NOT NULL,
    [ParentColumns] NVARCHAR (1000) NOT NULL,
    [Status]        NVARCHAR (12)   NOT NULL,
    [Kind]          NVARCHAR (12)   NOT NULL,
    [Note]          NVARCHAR (500)  NULL,
    [DecidedBy]     NVARCHAR (100)  NULL,
    [DecidedUtc]    DATETIME2 (7)   NOT NULL,
    CONSTRAINT [PK_EtlRelationships] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

