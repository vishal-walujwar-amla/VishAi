CREATE TABLE [rpt].[MigrationPlans] (
    [Id]         INT            IDENTITY (1, 1) NOT NULL,
    [Name]       NVARCHAR (100) NOT NULL,
    [PlanJson]   NVARCHAR (MAX) NOT NULL,
    [UpdatedBy]  NVARCHAR (100) NULL,
    [UpdatedUtc] DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_MigrationPlans] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_MigrationPlans_Name]
    ON [rpt].[MigrationPlans]([Name] ASC);


GO

