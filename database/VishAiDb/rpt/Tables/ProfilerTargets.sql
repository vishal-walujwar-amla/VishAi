CREATE TABLE [rpt].[ProfilerTargets] (
    [Id]           INT            IDENTITY (1, 1) NOT NULL,
    [ConnRef]      NVARCHAR (20)  NOT NULL,
    [DatabaseName] NVARCHAR (128) NOT NULL,
    [Environment]  NVARCHAR (20)  NOT NULL,
    [Notes]        NVARCHAR (500) NULL,
    [CreatedBy]    NVARCHAR (100) NULL,
    [CreatedUtc]   DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_ProfilerTargets] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_ProfilerTargets]
    ON [rpt].[ProfilerTargets]([ConnRef] ASC, [DatabaseName] ASC);


GO

