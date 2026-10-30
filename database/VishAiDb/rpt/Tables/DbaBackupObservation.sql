CREATE TABLE [rpt].[DbaBackupObservation] (
    [Id]                    BIGINT           IDENTITY (1, 1) NOT NULL,
    [TargetId]              INT              NOT NULL,
    [DatabaseName]          NVARCHAR (128)   NOT NULL,
    [BackupSetId]           INT              NOT NULL,
    [Type]                  NVARCHAR (4)     NOT NULL,
    [StartLocal]            DATETIME2 (7)    NOT NULL,
    [FinishLocal]           DATETIME2 (7)    NOT NULL,
    [StartUtc]              DATETIME2 (7)    NOT NULL,
    [FinishUtc]             DATETIME2 (7)    NOT NULL,
    [SizeBytes]             BIGINT           NULL,
    [CompressedBytes]       BIGINT           NULL,
    [IsCopyOnly]            BIT              NOT NULL,
    [HasChecksum]           BIT              NOT NULL,
    [IsCompressed]          BIT              NOT NULL,
    [IsEncrypted]           BIT              NOT NULL,
    [IsDamaged]             BIT              NOT NULL,
    [IsSnapshot]            BIT              NOT NULL,
    [DeviceType]            NVARCHAR (40)    NULL,
    [PhysicalDevice]        NVARCHAR (300)   NULL,
    [FirstLsn]              DECIMAL (25)     NULL,
    [LastLsn]               DECIMAL (25)     NULL,
    [CheckpointLsn]         DECIMAL (25)     NULL,
    [DatabaseBackupLsn]     DECIMAL (25)     NULL,
    [DifferentialBaseLsn]   DECIMAL (25)     NULL,
    [FirstRecoveryForkGuid] UNIQUEIDENTIFIER NULL,
    [LastRecoveryForkGuid]  UNIQUEIDENTIFIER NULL,
    [RecoveryModel]         NVARCHAR (20)    NULL,
    [CollectedUtc]          DATETIME2 (7)    NOT NULL,
    CONSTRAINT [PK_DbaBackupObservation] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_DbaBackupObservation_Db]
    ON [rpt].[DbaBackupObservation]([TargetId] ASC, [DatabaseName] ASC, [Type] ASC, [FinishUtc] DESC);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_DbaBackupObservation]
    ON [rpt].[DbaBackupObservation]([TargetId] ASC, [BackupSetId] ASC);


GO

