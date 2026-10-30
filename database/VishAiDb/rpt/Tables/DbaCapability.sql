CREATE TABLE [rpt].[DbaCapability] (
    [Id]          INT             IDENTITY (1, 1) NOT NULL,
    [TargetId]    INT             NOT NULL,
    [Key]         NVARCHAR (60)   NOT NULL,
    [Status]      NVARCHAR (20)   NOT NULL,
    [Detail]      NVARCHAR (1000) NULL,
    [Remediation] NVARCHAR (1000) NULL,
    [CheckedUtc]  DATETIME2 (7)   NOT NULL,
    CONSTRAINT [PK_DbaCapability] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_DbaCapability]
    ON [rpt].[DbaCapability]([TargetId] ASC, [Key] ASC);


GO

