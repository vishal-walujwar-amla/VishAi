CREATE TABLE [rpt].[ProfilerEntityMaps] (
    [Id]         INT            IDENTITY (1, 1) NOT NULL,
    [TargetId]   INT            NOT NULL,
    [Entity]     NVARCHAR (128) NOT NULL,
    [Operation]  NVARCHAR (128) NOT NULL,
    [Kind]       NVARCHAR (20)  NOT NULL,
    [Pattern]    NVARCHAR (400) NOT NULL,
    [Notes]      NVARCHAR (500) NULL,
    [Enabled]    BIT            NOT NULL,
    [CreatedBy]  NVARCHAR (100) NULL,
    [CreatedUtc] DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_ProfilerEntityMaps] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

