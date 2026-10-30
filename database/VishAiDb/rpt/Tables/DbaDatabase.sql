CREATE TABLE [rpt].[DbaDatabase] (
    [Id]                       INT            IDENTITY (1, 1) NOT NULL,
    [TargetId]                 INT            NOT NULL,
    [Name]                     NVARCHAR (128) NOT NULL,
    [State]                    NVARCHAR (60)  NOT NULL,
    [RecoveryModel]            NVARCHAR (20)  NULL,
    [PreviousRecoveryModel]    NVARCHAR (20)  NULL,
    [RecoveryChangedUtc]       DATETIME2 (7)  NULL,
    [CompatibilityLevel]       INT            NULL,
    [CreateDateServer]         DATETIME2 (7)  NULL,
    [LastRestoreServer]        DATETIME2 (7)  NULL,
    [IsReadOnly]               BIT            NOT NULL,
    [IsSystem]                 BIT            NOT NULL,
    [IsStandby]                BIT            NOT NULL,
    [InAvailabilityGroup]      BIT            NOT NULL,
    [IsPreferredBackupReplica] BIT            NULL,
    [Included]                 BIT            NOT NULL,
    [FirstSeenUtc]             DATETIME2 (7)  NOT NULL,
    [LastSeenUtc]              DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_DbaDatabase] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_DbaDatabase]
    ON [rpt].[DbaDatabase]([TargetId] ASC, [Name] ASC);


GO

