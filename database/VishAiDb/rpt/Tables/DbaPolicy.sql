CREATE TABLE [rpt].[DbaPolicy] (
    [Id]         INT            IDENTITY (1, 1) NOT NULL,
    [Scope]      NVARCHAR (20)  NOT NULL,
    [ScopeKey]   NVARCHAR (200) NOT NULL,
    [Key]        NVARCHAR (40)  NOT NULL,
    [Json]       NVARCHAR (MAX) NOT NULL,
    [UpdatedUtc] DATETIME2 (7)  NOT NULL,
    [UpdatedBy]  NVARCHAR (100) NULL,
    CONSTRAINT [PK_DbaPolicy] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_DbaPolicy]
    ON [rpt].[DbaPolicy]([Scope] ASC, [ScopeKey] ASC, [Key] ASC);


GO

