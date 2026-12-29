using Microsoft.Data.SqlClient;

namespace ReportScheduler.Data;

/// <summary>
/// Creates the scheduler's tables in schema [rpt] if they don't exist. Safe to run on every start.
/// (Hangfire creates its own [HangFire] schema automatically.)
/// </summary>
public static class DbBootstrapper
{
    private static readonly string[] Statements =
    {
        "IF SCHEMA_ID('rpt') IS NULL EXEC('CREATE SCHEMA rpt');",

        """
        IF OBJECT_ID('rpt.SmtpConfigurations') IS NULL
        CREATE TABLE rpt.SmtpConfigurations (
            Id                INT            NOT NULL CONSTRAINT PK_SmtpConfigurations PRIMARY KEY
                                               CONSTRAINT CK_SmtpConfigurations_Singleton CHECK (Id = 1),
            Host              NVARCHAR(255)  NOT NULL,
            Port              INT            NOT NULL,
            Security          NVARCHAR(30)   NOT NULL,
            Username          NVARCHAR(255)  NULL,
            PasswordProtected NVARCHAR(4000) NULL,
            FromAddress       NVARCHAR(320)  NOT NULL,
            FromName          NVARCHAR(200)  NOT NULL,
            UpdatedUtc        DATETIME2      NOT NULL
        );
        """,

        "IF COL_LENGTH('rpt.SmtpConfigurations','Provider') IS NULL ALTER TABLE rpt.SmtpConfigurations ADD Provider NVARCHAR(20) NOT NULL CONSTRAINT DF_SmtpConfigurations_Provider DEFAULT ('Smtp');",
        "IF COL_LENGTH('rpt.SmtpConfigurations','FailureNotificationEmail') IS NULL ALTER TABLE rpt.SmtpConfigurations ADD FailureNotificationEmail NVARCHAR(320) NULL;",

        """
        IF OBJECT_ID('rpt.TargetDatabases') IS NULL
        CREATE TABLE rpt.TargetDatabases (
            Id                        INT IDENTITY(1,1) CONSTRAINT PK_TargetDatabases PRIMARY KEY,
            Name                      NVARCHAR(100)  NOT NULL CONSTRAINT UQ_TargetDatabases_Name UNIQUE,
            Description               NVARCHAR(500)  NULL,
            ConnectionStringProtected NVARCHAR(MAX)  NOT NULL,
            IsActive                  BIT            NOT NULL CONSTRAINT DF_TargetDatabases_IsActive DEFAULT (1),
            CreatedUtc                DATETIME2      NOT NULL CONSTRAINT DF_TargetDatabases_Created DEFAULT (SYSUTCDATETIME())
        );
        """,

        """
        IF OBJECT_ID('rpt.Reports') IS NULL
        CREATE TABLE rpt.Reports (
            Id                    INT IDENTITY(1,1) CONSTRAINT PK_Reports PRIMARY KEY,
            Name                  NVARCHAR(150)  NOT NULL,
            TargetDatabaseId      INT            NOT NULL CONSTRAINT FK_Reports_TargetDatabases REFERENCES rpt.TargetDatabases(Id),
            SqlQuery              NVARCHAR(MAX)  NOT NULL,
            CronExpression        NVARCHAR(100)  NOT NULL,
            TimeZoneId            NVARCHAR(100)  NOT NULL,
            Recipients            NVARCHAR(2000) NOT NULL,
            Cc                    NVARCHAR(2000) NULL,
            Subject               NVARCHAR(300)  NOT NULL,
            BodyIntro             NVARCHAR(MAX)  NULL,
            IncludeHtmlTable      BIT            NOT NULL CONSTRAINT DF_Reports_Html  DEFAULT (1),
            AttachExcel           BIT            NOT NULL CONSTRAINT DF_Reports_Xlsx  DEFAULT (1),
            AttachCsv             BIT            NOT NULL CONSTRAINT DF_Reports_Csv   DEFAULT (0),
            SkipIfEmpty           BIT            NOT NULL CONSTRAINT DF_Reports_Skip  DEFAULT (0),
            CommandTimeoutSeconds INT            NOT NULL CONSTRAINT DF_Reports_Tmo   DEFAULT (300),
            IsEnabled             BIT            NOT NULL CONSTRAINT DF_Reports_On    DEFAULT (1),
            LastRunUtc            DATETIME2      NULL,
            LastStatus            NVARCHAR(20)   NULL,
            CreatedUtc            DATETIME2      NOT NULL CONSTRAINT DF_Reports_Created DEFAULT (SYSUTCDATETIME()),
            UpdatedUtc            DATETIME2      NOT NULL CONSTRAINT DF_Reports_Updated DEFAULT (SYSUTCDATETIME())
        );
        """,

        """
        IF OBJECT_ID('rpt.ReportRuns') IS NULL
        BEGIN
            CREATE TABLE rpt.ReportRuns (
                Id           BIGINT IDENTITY(1,1) CONSTRAINT PK_ReportRuns PRIMARY KEY,
                ReportId     INT           NOT NULL CONSTRAINT FK_ReportRuns_Reports REFERENCES rpt.Reports(Id) ON DELETE CASCADE,
                StartedUtc   DATETIME2     NOT NULL,
                DurationMs   INT           NOT NULL,
                RowsReturned INT           NOT NULL,
                Status       NVARCHAR(20)  NOT NULL,
                TriggeredBy  NVARCHAR(100) NULL,
                Error        NVARCHAR(MAX) NULL
            );
            CREATE INDEX IX_ReportRuns_Report_Started ON rpt.ReportRuns (ReportId, StartedUtc DESC);
        END
        """,

        """
        IF OBJECT_ID('rpt.BackupSettings') IS NULL
        CREATE TABLE rpt.BackupSettings (
            Id                        INT           NOT NULL CONSTRAINT PK_BackupSettings PRIMARY KEY
                                                    CONSTRAINT CK_BackupSettings_Singleton CHECK (Id = 1),
            StorageConnectionProtected NVARCHAR(4000) NULL,
            Container                 NVARCHAR(63)  NOT NULL,
            LinkExpiryHours           INT           NOT NULL,
            TenantId                  NVARCHAR(100) NULL,
            ClientId                  NVARCHAR(100) NULL,
            ClientSecretProtected     NVARCHAR(4000) NULL,
            SubscriptionId            NVARCHAR(100) NULL,
            ResourceGroup             NVARCHAR(200) NULL,
            UpdatedUtc                DATETIME2     NOT NULL
        );
        """,

        """
        IF OBJECT_ID('rpt.BackupJobs') IS NULL
        CREATE TABLE rpt.BackupJobs (
            Id               INT IDENTITY(1,1) CONSTRAINT PK_BackupJobs PRIMARY KEY,
            Name             NVARCHAR(150)  NOT NULL,
            TargetDatabaseId INT            NOT NULL CONSTRAINT FK_BackupJobs_TargetDatabases REFERENCES rpt.TargetDatabases(Id),
            Mode             NVARCHAR(20)   NOT NULL,
            BlobFolder       NVARCHAR(200)  NULL,
            CronExpression   NVARCHAR(100)  NOT NULL,
            TimeZoneId       NVARCHAR(100)  NOT NULL,
            Recipients       NVARCHAR(2000) NOT NULL,
            Cc               NVARCHAR(2000) NULL,
            Subject          NVARCHAR(300)  NOT NULL,
            TimeoutMinutes   INT            NOT NULL CONSTRAINT DF_BackupJobs_Tmo DEFAULT (240),
            IsEnabled        BIT            NOT NULL CONSTRAINT DF_BackupJobs_On DEFAULT (1),
            LastRunUtc       DATETIME2      NULL,
            LastStatus       NVARCHAR(20)   NULL,
            CreatedUtc       DATETIME2      NOT NULL CONSTRAINT DF_BackupJobs_Created DEFAULT (SYSUTCDATETIME()),
            UpdatedUtc       DATETIME2      NOT NULL CONSTRAINT DF_BackupJobs_Updated DEFAULT (SYSUTCDATETIME())
        );
        """,

        """
        IF OBJECT_ID('rpt.BackupRuns') IS NULL
        BEGIN
            CREATE TABLE rpt.BackupRuns (
                Id          BIGINT IDENTITY(1,1) CONSTRAINT PK_BackupRuns PRIMARY KEY,
                JobId       INT            NOT NULL CONSTRAINT FK_BackupRuns_BackupJobs REFERENCES rpt.BackupJobs(Id) ON DELETE CASCADE,
                StartedUtc  DATETIME2      NOT NULL,
                DurationMs  INT            NOT NULL,
                Status      NVARCHAR(20)   NOT NULL,
                BlobName    NVARCHAR(500)  NULL,
                SizeBytes   BIGINT         NULL,
                TriggeredBy NVARCHAR(100)  NULL,
                Error       NVARCHAR(MAX)  NULL
            );
            CREATE INDEX IX_BackupRuns_Job_Started ON rpt.BackupRuns (JobId, StartedUtc DESC);
        END
        """,

        """
        IF OBJECT_ID('rpt.BackupStorageAccounts') IS NULL
        CREATE TABLE rpt.BackupStorageAccounts (
            Id                   INT IDENTITY(1,1) CONSTRAINT PK_BackupStorageAccounts PRIMARY KEY,
            Name                 NVARCHAR(100)  NOT NULL CONSTRAINT UQ_BackupStorageAccounts_Name UNIQUE,
            ConnectionProtected  NVARCHAR(4000) NOT NULL,
            Container            NVARCHAR(63)   NOT NULL,
            LinkExpiryHours      INT            NOT NULL CONSTRAINT DF_BackupStorageAccounts_Link DEFAULT (72),
            CreatedUtc           DATETIME2      NOT NULL CONSTRAINT DF_BackupStorageAccounts_Created DEFAULT (SYSUTCDATETIME()),
            UpdatedUtc           DATETIME2      NOT NULL CONSTRAINT DF_BackupStorageAccounts_Updated DEFAULT (SYSUTCDATETIME())
        );
        """,

        "IF COL_LENGTH('rpt.BackupSettings','StagingConnectionProtected') IS NULL ALTER TABLE rpt.BackupSettings ADD StagingConnectionProtected NVARCHAR(4000) NULL;",
        "IF COL_LENGTH('rpt.BackupJobs','Mode') IS NOT NULL AND (SELECT max_length FROM sys.columns WHERE object_id = OBJECT_ID('rpt.BackupJobs') AND name = 'Mode') < 60 ALTER TABLE rpt.BackupJobs ALTER COLUMN Mode NVARCHAR(30) NOT NULL;",
        "IF COL_LENGTH('rpt.BackupJobs','StorageAccountId') IS NULL ALTER TABLE rpt.BackupJobs ADD StorageAccountId INT NULL;",
        "IF COL_LENGTH('rpt.BackupJobs','DatabaseName') IS NULL ALTER TABLE rpt.BackupJobs ADD DatabaseName NVARCHAR(128) NULL;",
        "IF COL_LENGTH('rpt.BackupJobs','IsOneTime') IS NULL ALTER TABLE rpt.BackupJobs ADD IsOneTime BIT NOT NULL CONSTRAINT DF_BackupJobs_OneTime DEFAULT (0);",
        "IF COL_LENGTH('rpt.BackupRuns','DatabaseName') IS NULL ALTER TABLE rpt.BackupRuns ADD DatabaseName NVARCHAR(128) NULL;",
        "IF COL_LENGTH('rpt.BackupRuns','DatabaseSizeBytes') IS NULL ALTER TABLE rpt.BackupRuns ADD DatabaseSizeBytes BIGINT NULL;",
        "IF COL_LENGTH('rpt.BackupRuns','HangfireJobId') IS NULL ALTER TABLE rpt.BackupRuns ADD HangfireJobId NVARCHAR(30) NULL;",
        "IF COL_LENGTH('rpt.BackupRuns','Phase') IS NULL ALTER TABLE rpt.BackupRuns ADD Phase NVARCHAR(150) NULL;",
        "IF COL_LENGTH('rpt.BackupRuns','EstimatedMs') IS NULL ALTER TABLE rpt.BackupRuns ADD EstimatedMs BIGINT NULL;",
        "IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_BackupJobs_StorageAccounts') ALTER TABLE rpt.BackupJobs ADD CONSTRAINT FK_BackupJobs_StorageAccounts FOREIGN KEY (StorageAccountId) REFERENCES rpt.BackupStorageAccounts(Id);",

        // One-time migration: the earlier single scheduler-wide storage setting becomes the first named account.
        """
        IF NOT EXISTS (SELECT 1 FROM rpt.BackupStorageAccounts)
           AND EXISTS (SELECT 1 FROM rpt.BackupSettings WHERE StorageConnectionProtected IS NOT NULL)
        INSERT INTO rpt.BackupStorageAccounts (Name, ConnectionProtected, Container, LinkExpiryHours)
        SELECT 'Default', StorageConnectionProtected, Container, LinkExpiryHours FROM rpt.BackupSettings WHERE StorageConnectionProtected IS NOT NULL;
        """,

        // ---- Monitoring module ----
        "IF COL_LENGTH('rpt.TargetDatabases','MonitorEnabled') IS NULL ALTER TABLE rpt.TargetDatabases ADD MonitorEnabled BIT NOT NULL CONSTRAINT DF_TargetDatabases_MonEnabled DEFAULT (0);",
        "IF COL_LENGTH('rpt.TargetDatabases','MonitorGroup') IS NULL ALTER TABLE rpt.TargetDatabases ADD MonitorGroup NVARCHAR(50) NULL;",
        "IF OBJECT_ID('rpt.MonitorAlerts') IS NOT NULL AND COL_LENGTH('rpt.MonitorAlerts','ClearedUtc') IS NULL ALTER TABLE rpt.MonitorAlerts ADD ClearedUtc DATETIME2 NULL;",
        "IF OBJECT_ID('rpt.MonitorAlerts') IS NOT NULL AND COL_LENGTH('rpt.MonitorAlerts','ClearedBy') IS NULL ALTER TABLE rpt.MonitorAlerts ADD ClearedBy NVARCHAR(100) NULL;",
        "IF OBJECT_ID('rpt.MonitorAlerts') IS NOT NULL AND COL_LENGTH('rpt.MonitorAlerts','EvidenceJson') IS NULL ALTER TABLE rpt.MonitorAlerts ADD EvidenceJson NVARCHAR(MAX) NULL;",
        "IF OBJECT_ID('rpt.AiSettings') IS NOT NULL AND COL_LENGTH('rpt.AiSettings','WorkspaceId') IS NULL ALTER TABLE rpt.AiSettings ADD WorkspaceId NVARCHAR(100) NULL;",
        // Gemini and ChatGPT next to Claude (2026-12-29): the chosen service and each one's own encrypted key and model.
        "IF OBJECT_ID('rpt.AiSettings') IS NOT NULL AND COL_LENGTH('rpt.AiSettings','Provider') IS NULL ALTER TABLE rpt.AiSettings ADD Provider NVARCHAR(20) NULL;",
        "IF OBJECT_ID('rpt.AiSettings') IS NOT NULL AND COL_LENGTH('rpt.AiSettings','GeminiKeyProtected') IS NULL ALTER TABLE rpt.AiSettings ADD GeminiKeyProtected NVARCHAR(MAX) NULL;",
        "IF OBJECT_ID('rpt.AiSettings') IS NOT NULL AND COL_LENGTH('rpt.AiSettings','GeminiModel') IS NULL ALTER TABLE rpt.AiSettings ADD GeminiModel NVARCHAR(100) NULL;",
        "IF OBJECT_ID('rpt.AiSettings') IS NOT NULL AND COL_LENGTH('rpt.AiSettings','OpenAiKeyProtected') IS NULL ALTER TABLE rpt.AiSettings ADD OpenAiKeyProtected NVARCHAR(MAX) NULL;",
        "IF OBJECT_ID('rpt.AiSettings') IS NOT NULL AND COL_LENGTH('rpt.AiSettings','OpenAiModel') IS NULL ALTER TABLE rpt.AiSettings ADD OpenAiModel NVARCHAR(100) NULL;",
        "IF COL_LENGTH('rpt.TargetDatabases','LastCheckUtc') IS NULL ALTER TABLE rpt.TargetDatabases ADD LastCheckUtc DATETIME2 NULL;",
        "IF COL_LENGTH('rpt.TargetDatabases','LastCheckOk') IS NULL ALTER TABLE rpt.TargetDatabases ADD LastCheckOk BIT NULL;",
        "IF COL_LENGTH('rpt.TargetDatabases','LastCheckMs') IS NULL ALTER TABLE rpt.TargetDatabases ADD LastCheckMs INT NULL;",
        "IF COL_LENGTH('rpt.TargetDatabases','LastCheckMessage') IS NULL ALTER TABLE rpt.TargetDatabases ADD LastCheckMessage NVARCHAR(500) NULL;",
        "IF COL_LENGTH('rpt.TargetDatabases','AllowChanges') IS NULL ALTER TABLE rpt.TargetDatabases ADD AllowChanges BIT NOT NULL CONSTRAINT DF_TargetDatabases_AllowChanges DEFAULT (0);",

        """
        IF OBJECT_ID('rpt.MonitorAudit') IS NULL
        BEGIN
            CREATE TABLE rpt.MonitorAudit (
                Id           BIGINT IDENTITY(1,1) CONSTRAINT PK_MonitorAudit PRIMARY KEY,
                WhenUtc      DATETIME2      NOT NULL CONSTRAINT DF_MonitorAudit_When DEFAULT (SYSUTCDATETIME()),
                UserName     NVARCHAR(100)  NULL,
                TargetId     INT            NULL,
                TargetName   NVARCHAR(100)  NULL,
                DatabaseName NVARCHAR(128)  NULL,
                Action       NVARCHAR(30)   NOT NULL,
                Statement    NVARCHAR(MAX)  NULL,
                Success      BIT            NOT NULL,
                DurationMs   INT            NOT NULL,
                Detail       NVARCHAR(MAX)  NULL
            );
            CREATE INDEX IX_MonitorAudit_When ON rpt.MonitorAudit (WhenUtc DESC);
        END
        """,

        """
        IF OBJECT_ID('rpt.AiSettings') IS NULL
        CREATE TABLE rpt.AiSettings (
            Id              INT            NOT NULL CONSTRAINT PK_AiSettings PRIMARY KEY CONSTRAINT CK_AiSettings_Singleton CHECK (Id = 1),
            ApiKeyProtected NVARCHAR(4000) NULL,
            Model           NVARCHAR(100)  NOT NULL,
            RedactLiterals  BIT            NOT NULL CONSTRAINT DF_AiSettings_Redact DEFAULT (1),
            UpdatedUtc      DATETIME2      NOT NULL
        );
        """,

        """
        IF OBJECT_ID('rpt.TuningRuns') IS NULL
        BEGIN
            CREATE TABLE rpt.TuningRuns (
                Id                  BIGINT IDENTITY(1,1) CONSTRAINT PK_TuningRuns PRIMARY KEY,
                TargetId            INT            NOT NULL,
                TargetName          NVARCHAR(100)  NOT NULL,
                DatabaseName        NVARCHAR(128)  NULL,
                CreatedUtc          DATETIME2      NOT NULL CONSTRAINT DF_TuningRuns_Created DEFAULT (SYSUTCDATETIME()),
                Status              NVARCHAR(20)   NOT NULL,
                Summary             NVARCHAR(MAX)  NULL,
                RecommendationsJson NVARCHAR(MAX)  NULL,
                Error               NVARCHAR(MAX)  NULL,
                Model               NVARCHAR(100)  NULL,
                TriggeredBy         NVARCHAR(100)  NULL
            );
            CREATE INDEX IX_TuningRuns_Target_Created ON rpt.TuningRuns (TargetId, CreatedUtc DESC);
        END
        """,

        """
        IF OBJECT_ID('rpt.ChangeAuditRuns') IS NULL
        BEGIN
            CREATE TABLE rpt.ChangeAuditRuns (
                Id              BIGINT IDENTITY(1,1) CONSTRAINT PK_ChangeAuditRuns PRIMARY KEY,
                TargetId        INT            NOT NULL,
                TargetName      NVARCHAR(100)  NOT NULL,
                DatabaseName    NVARCHAR(128)  NULL,
                FromTime        DATETIME2      NOT NULL,
                ToTime          DATETIME2      NOT NULL,
                OptionsJson     NVARCHAR(MAX)  NULL,
                Status          NVARCHAR(20)   NOT NULL,
                Summary         NVARCHAR(500)  NULL,
                ReportProtected NVARCHAR(MAX)  NULL,
                Error           NVARCHAR(MAX)  NULL,
                CreatedUtc      DATETIME2      NOT NULL CONSTRAINT DF_ChangeAuditRuns_Created DEFAULT (SYSUTCDATETIME()),
                FinishedUtc     DATETIME2      NULL,
                TriggeredBy     NVARCHAR(100)  NULL
            );
            CREATE INDEX IX_ChangeAuditRuns_Target_Created ON rpt.ChangeAuditRuns (TargetId, CreatedUtc DESC);
        END
        """,

        """
        IF OBJECT_ID('rpt.DbaActionRuns') IS NULL
        BEGIN
            CREATE TABLE rpt.DbaActionRuns (
                Id           BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaActionRuns PRIMARY KEY,
                TargetId     INT            NOT NULL,
                TargetName   NVARCHAR(100)  NOT NULL,
                ActionKey    NVARCHAR(50)   NOT NULL,
                Summary      NVARCHAR(500)  NOT NULL,
                DatabaseName NVARCHAR(128)  NULL,
                [Sql]        NVARCHAR(MAX)  NOT NULL,
                Status       NVARCHAR(20)   NOT NULL,
                CreatedUtc   DATETIME2      NOT NULL CONSTRAINT DF_DbaActionRuns_Created DEFAULT (SYSUTCDATETIME()),
                StartedUtc   DATETIME2      NULL,
                FinishedUtc  DATETIME2      NULL,
                DurationMs   INT            NOT NULL CONSTRAINT DF_DbaActionRuns_Dur DEFAULT (0),
                Messages     NVARCHAR(MAX)  NULL,
                ResultJson   NVARCHAR(MAX)  NULL,
                Error        NVARCHAR(MAX)  NULL,
                TriggeredBy  NVARCHAR(100)  NULL
            );
            CREATE INDEX IX_DbaActionRuns_Target_Created ON rpt.DbaActionRuns (TargetId, CreatedUtc DESC);
        END
        """,
        "IF OBJECT_ID('rpt.DbaActionRuns') IS NOT NULL AND COL_LENGTH('rpt.DbaActionRuns','SecretsProtected') IS NULL ALTER TABLE rpt.DbaActionRuns ADD SecretsProtected NVARCHAR(MAX) NULL;",
        """
        IF OBJECT_ID('rpt.MonitorSamples') IS NULL
        BEGIN
            CREATE TABLE rpt.MonitorSamples (
                Id          BIGINT IDENTITY(1,1) CONSTRAINT PK_MonitorSamples PRIMARY KEY,
                TargetId    INT       NOT NULL,
                SampledUtc  DATETIME2 NOT NULL,
                State       TINYINT   NOT NULL,
                Cpu         FLOAT NULL, Memory FLOAT NULL, OsMemUsed FLOAT NULL, DataIo FLOAT NULL, LogWrite FLOAT NULL, Worker FLOAT NULL,
                MinDiskFree FLOAT NULL, LogUsed FLOAT NULL, BatchReqSec FLOAT NULL,
                Ple INT NULL, Sessions INT NULL, Active INT NULL, Blocked INT NULL, LongestSec INT NULL, Connections INT NULL, Deadlocks INT NULL,
                PollMs      INT       NOT NULL
            );
            CREATE INDEX IX_MonitorSamples_Target_Time ON rpt.MonitorSamples (TargetId, SampledUtc DESC);
        END
        """,

        """
        IF OBJECT_ID('rpt.MonitorAlerts') IS NULL
        BEGIN
            CREATE TABLE rpt.MonitorAlerts (
                Id               BIGINT IDENTITY(1,1) CONSTRAINT PK_MonitorAlerts PRIMARY KEY,
                TargetId         INT            NOT NULL,
                TargetName       NVARCHAR(100)  NOT NULL,
                Kind             NVARCHAR(30)   NOT NULL,
                AlertKey         NVARCHAR(200)  NOT NULL,
                Severity         NVARCHAR(10)   NOT NULL,
                Title            NVARCHAR(300)  NOT NULL,
                Detail           NVARCHAR(MAX)  NULL,
                Value            FLOAT          NULL,
                OpenedUtc        DATETIME2      NOT NULL,
                LastSeenUtc      DATETIME2      NOT NULL,
                ClosedUtc        DATETIME2      NULL,
                Occurrences      INT            NOT NULL CONSTRAINT DF_MonitorAlerts_Occ DEFAULT (1),
                AckedBy          NVARCHAR(100)  NULL,
                AckedUtc         DATETIME2      NULL,
                Notified         BIT            NOT NULL CONSTRAINT DF_MonitorAlerts_Notified DEFAULT (0),
                ResolvedNotified BIT            NOT NULL CONSTRAINT DF_MonitorAlerts_RNotified DEFAULT (0)
            );
            CREATE INDEX IX_MonitorAlerts_Target_Kind ON rpt.MonitorAlerts (TargetId, Kind, AlertKey, ClosedUtc);
            CREATE INDEX IX_MonitorAlerts_Opened ON rpt.MonitorAlerts (OpenedUtc DESC);
        END
        """,

        """
        IF OBJECT_ID('rpt.MonitorSettings') IS NULL
        CREATE TABLE rpt.MonitorSettings (
            Id         INT           NOT NULL CONSTRAINT PK_MonitorSettings PRIMARY KEY,
            Json       NVARCHAR(MAX) NOT NULL,
            UpdatedUtc DATETIME2     NOT NULL
        );
        """,
        """
        IF OBJECT_ID('rpt.InsightRuns') IS NULL
        BEGIN
            CREATE TABLE rpt.InsightRuns (
                Id           BIGINT IDENTITY(1,1) CONSTRAINT PK_InsightRuns PRIMARY KEY,
                Kind         NVARCHAR(20)   NOT NULL,
                TargetId     INT            NOT NULL,
                TargetName   NVARCHAR(100)  NOT NULL,
                DatabaseName NVARCHAR(128)  NULL,
                CreatedUtc   DATETIME2      NOT NULL,
                Status       NVARCHAR(20)   NOT NULL,
                Score        INT            NULL,
                Summary      NVARCHAR(500)  NULL,
                ResultJson   NVARCHAR(MAX)  NULL,
                Error        NVARCHAR(MAX)  NULL,
                DurationMs   INT            NOT NULL CONSTRAINT DF_InsightRuns_Dur DEFAULT (0),
                TriggeredBy  NVARCHAR(100)  NULL
            );
            CREATE INDEX IX_InsightRuns_Kind_Target ON rpt.InsightRuns (Kind, TargetId, CreatedUtc DESC);
        END
        """,
        """
        IF OBJECT_ID('rpt.DataQualityRules') IS NULL
        BEGIN
            CREATE TABLE rpt.DataQualityRules (
                Id            INT IDENTITY(1,1) CONSTRAINT PK_DataQualityRules PRIMARY KEY,
                TargetId      INT            NOT NULL,
                DatabaseName  NVARCHAR(128)  NULL,
                Name          NVARCHAR(150)  NOT NULL,
                Description   NVARCHAR(500)  NULL,
                Sql           NVARCHAR(MAX)  NOT NULL,
                Severity      NVARCHAR(10)   NOT NULL,
                MaxViolations BIGINT         NOT NULL CONSTRAINT DF_DQRules_Max DEFAULT (0),
                Enabled       BIT            NOT NULL CONSTRAINT DF_DQRules_Enabled DEFAULT (1),
                CreatedBy     NVARCHAR(100)  NULL,
                CreatedUtc    DATETIME2      NOT NULL,
                LastRunUtc    DATETIME2      NULL,
                LastViolations BIGINT        NULL,
                LastError     NVARCHAR(1000) NULL
            );
            CREATE INDEX IX_DQRules_Target ON rpt.DataQualityRules (TargetId, DatabaseName);
        END
        """,
        """
        IF OBJECT_ID('rpt.AppUsers') IS NULL
        BEGIN
            CREATE TABLE rpt.AppUsers (
                Id             INT IDENTITY(1,1) CONSTRAINT PK_AppUsers PRIMARY KEY,
                UserName       NVARCHAR(100)  NOT NULL,
                DisplayName    NVARCHAR(150)  NOT NULL,
                Email          NVARCHAR(200)  NULL,
                PasswordHash   NVARCHAR(500)  NOT NULL,
                Role           NVARCHAR(20)   NOT NULL,
                IsActive       BIT            NOT NULL CONSTRAINT DF_AppUsers_Active DEFAULT (1),
                CreatedUtc     DATETIME2      NOT NULL,
                CreatedBy      NVARCHAR(100)  NULL,
                LastLoginUtc   DATETIME2      NULL,
                FailedLogins   INT            NOT NULL CONSTRAINT DF_AppUsers_Failed DEFAULT (0),
                LockedUntilUtc DATETIME2      NULL
            );
            CREATE UNIQUE INDEX UX_AppUsers_UserName ON rpt.AppUsers (UserName);
        END
        """,
        """
        IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('rpt.AppUsers') AND name = 'Role' AND max_length < 120)
            ALTER TABLE rpt.AppUsers ALTER COLUMN Role NVARCHAR(60) NOT NULL;
        """,
        """
        IF OBJECT_ID('rpt.AppUsers') IS NOT NULL AND COL_LENGTH('rpt.AppUsers', 'SecurityStamp') IS NULL
            ALTER TABLE rpt.AppUsers ADD SecurityStamp NVARCHAR(64) NULL;
        """,
        """
        IF OBJECT_ID('rpt.Site24x7Settings') IS NULL
        CREATE TABLE rpt.Site24x7Settings (
            Id                    INT           NOT NULL CONSTRAINT PK_Site24x7Settings PRIMARY KEY,
            DataCenter            NVARCHAR(10)  NOT NULL,
            ClientId              NVARCHAR(200) NULL,
            ClientSecretProtected NVARCHAR(MAX) NULL,
            RefreshTokenProtected NVARCHAR(MAX) NULL,
            Enabled               BIT           NOT NULL,
            PollMinutes           INT           NOT NULL,
            Period                INT           NOT NULL,
            ReportEmails          NVARCHAR(500) NULL,
            EmailDaily            BIT           NOT NULL,
            UpdatedUtc            DATETIME2     NOT NULL
        );
        """,
        """
        IF OBJECT_ID('rpt.Site24x7Snapshots') IS NULL
        BEGIN
            CREATE TABLE rpt.Site24x7Snapshots (
                Id              BIGINT IDENTITY(1,1) CONSTRAINT PK_Site24x7Snapshots PRIMARY KEY,
                CollectedUtc    DATETIME2      NOT NULL,
                Period          INT            NOT NULL,
                Ok              BIT            NOT NULL,
                Error           NVARCHAR(1000) NULL,
                MonitorCount    INT            NOT NULL,
                DownCount       INT            NOT NULL,
                AvgAvailability FLOAT          NULL,
                Json            NVARCHAR(MAX)  NULL
            );
            CREATE INDEX IX_Site24x7Snapshots_Collected ON rpt.Site24x7Snapshots (CollectedUtc);
        END
        """,
        """
        IF OBJECT_ID('rpt.VishAiSettings') IS NULL
        CREATE TABLE rpt.VishAiSettings (
            Id           INT           NOT NULL CONSTRAINT PK_VishAiSettings PRIMARY KEY,
            Enabled      BIT           NOT NULL,
            Name         NVARCHAR(60)  NOT NULL,
            Organisation NVARCHAR(120) NOT NULL,
            Instructions NVARCHAR(MAX) NULL,
            WebSearch    BIT           NOT NULL,
            UpdatedUtc   DATETIME2     NOT NULL
        );
        """,
        """
        IF OBJECT_ID('rpt.VishAiDocuments') IS NULL
        CREATE TABLE rpt.VishAiDocuments (
            Id         BIGINT IDENTITY(1,1) CONSTRAINT PK_VishAiDocuments PRIMARY KEY,
            Title      NVARCHAR(300)  NOT NULL,
            Kind       NVARCHAR(10)   NOT NULL,
            Url        NVARCHAR(2000) NULL,
            [Text]     NVARCHAR(MAX)  NOT NULL,
            ChunkCount INT            NOT NULL,
            CreatedBy  NVARCHAR(100)  NULL,
            CreatedUtc DATETIME2      NOT NULL,
            UpdatedUtc DATETIME2      NOT NULL
        );
        """,
        """
        IF OBJECT_ID('rpt.VishAiChunks') IS NULL
        BEGIN
            CREATE TABLE rpt.VishAiChunks (
                Id         BIGINT IDENTITY(1,1) CONSTRAINT PK_VishAiChunks PRIMARY KEY,
                DocumentId BIGINT        NOT NULL,
                Ordinal    INT           NOT NULL,
                [Text]     NVARCHAR(MAX) NOT NULL
            );
            CREATE INDEX IX_VishAiChunks_Doc ON rpt.VishAiChunks (DocumentId);
        END
        """,
        """
        IF OBJECT_ID('rpt.VishAiMemories') IS NULL
        CREATE TABLE rpt.VishAiMemories (
            Id         BIGINT IDENTITY(1,1) CONSTRAINT PK_VishAiMemories PRIMARY KEY,
            [Text]     NVARCHAR(600) NOT NULL,
            CreatedBy  NVARCHAR(100) NULL,
            CreatedUtc DATETIME2     NOT NULL
        );
        """,
        """
        IF OBJECT_ID('rpt.VishAiConversations') IS NULL
        BEGIN
            CREATE TABLE rpt.VishAiConversations (
                Id         BIGINT IDENTITY(1,1) CONSTRAINT PK_VishAiConversations PRIMARY KEY,
                UserName   NVARCHAR(100) NOT NULL,
                Title      NVARCHAR(200) NOT NULL,
                CreatedUtc DATETIME2     NOT NULL,
                UpdatedUtc DATETIME2     NOT NULL
            );
            CREATE INDEX IX_VishAiConversations_User ON rpt.VishAiConversations (UserName, UpdatedUtc);
        END
        """,
        """
        IF OBJECT_ID('rpt.VishAiMessages') IS NULL
        BEGIN
            CREATE TABLE rpt.VishAiMessages (
                Id             BIGINT IDENTITY(1,1) CONSTRAINT PK_VishAiMessages PRIMARY KEY,
                ConversationId BIGINT        NOT NULL,
                Role           NVARCHAR(10)  NOT NULL,
                Content        NVARCHAR(MAX) NOT NULL,
                SourcesJson    NVARCHAR(MAX) NULL,
                UsedWeb        BIT           NOT NULL,
                Rating         INT           NULL,
                CreatedUtc     DATETIME2     NOT NULL
            );
            CREATE INDEX IX_VishAiMessages_Conv ON rpt.VishAiMessages (ConversationId);
        END
        """,
        """
        IF OBJECT_ID('rpt.AppRoles') IS NULL
        BEGIN
            CREATE TABLE rpt.AppRoles (
                Id          INT IDENTITY(1,1) CONSTRAINT PK_AppRoles PRIMARY KEY,
                Name        NVARCHAR(60)  NOT NULL,
                Description NVARCHAR(300) NULL,
                Permissions NVARCHAR(MAX) NOT NULL,
                CreatedUtc  DATETIME2     NOT NULL,
                CreatedBy   NVARCHAR(100) NULL
            );
            CREATE UNIQUE INDEX UX_AppRoles_Name ON rpt.AppRoles (Name);
        END
        """,
        """
        IF OBJECT_ID('rpt.AppUserTokens') IS NULL
        BEGIN
            CREATE TABLE rpt.AppUserTokens (
                Id         BIGINT IDENTITY(1,1) CONSTRAINT PK_AppUserTokens PRIMARY KEY,
                UserId     INT          NOT NULL,
                TokenHash  NVARCHAR(64) NOT NULL,
                Purpose    NVARCHAR(10) NOT NULL,
                CreatedUtc DATETIME2    NOT NULL,
                ExpiresUtc DATETIME2    NOT NULL,
                UsedUtc    DATETIME2    NULL
            );
            CREATE UNIQUE INDEX UX_AppUserTokens_Hash ON rpt.AppUserTokens (TokenHash);
            CREATE INDEX IX_AppUserTokens_User ON rpt.AppUserTokens (UserId);
        END
        """,
        """
        IF OBJECT_ID('rpt.UserPreferences') IS NULL
        BEGIN
            CREATE TABLE rpt.UserPreferences (
                Id         BIGINT IDENTITY(1,1) CONSTRAINT PK_UserPreferences PRIMARY KEY,
                UserName   NVARCHAR(100) NOT NULL,
                [Key]      NVARCHAR(100) NOT NULL,
                Json       NVARCHAR(MAX) NOT NULL,
                UpdatedUtc DATETIME2     NOT NULL
            );
            CREATE UNIQUE INDEX UX_UserPreferences ON rpt.UserPreferences (UserName, [Key]);
        END
        """,
        """
        IF OBJECT_ID('rpt.DataQualityKeyHints') IS NULL
        CREATE TABLE rpt.DataQualityKeyHints (
            Id           INT IDENTITY(1,1) CONSTRAINT PK_DataQualityKeyHints PRIMARY KEY,
            TargetId     INT NOT NULL,
            DatabaseName NVARCHAR(128) NULL,
            TableName    NVARCHAR(300) NOT NULL,
            ColumnName   NVARCHAR(128) NULL,
            Mode         NVARCHAR(10) NOT NULL,
            KeyColumns   NVARCHAR(600) NULL,
            Note         NVARCHAR(500) NULL,
            CreatedBy    NVARCHAR(100) NULL,
            CreatedUtc   DATETIME2 NOT NULL
        );
        """,
        """
        IF OBJECT_ID('rpt.MigrationConnections') IS NULL
        CREATE TABLE rpt.MigrationConnections (
            Id         INT IDENTITY(1,1) CONSTRAINT PK_MigrationConnections PRIMARY KEY,
            Name       NVARCHAR(100) NOT NULL,
            Protected  NVARCHAR(MAX) NOT NULL,
            Summary    NVARCHAR(300) NOT NULL,
            Note       NVARCHAR(500) NULL,
            CreatedBy  NVARCHAR(100) NULL,
            CreatedUtc DATETIME2 NOT NULL
        );
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_MigrationConnections_Name' AND object_id = OBJECT_ID('rpt.MigrationConnections'))
            CREATE UNIQUE INDEX UX_MigrationConnections_Name ON rpt.MigrationConnections (Name);
        """,
        """
        IF OBJECT_ID('rpt.MigrationPlans') IS NULL
        CREATE TABLE rpt.MigrationPlans (
            Id         INT IDENTITY(1,1) CONSTRAINT PK_MigrationPlans PRIMARY KEY,
            Name       NVARCHAR(100) NOT NULL,
            PlanJson   NVARCHAR(MAX) NOT NULL,
            UpdatedBy  NVARCHAR(100) NULL,
            UpdatedUtc DATETIME2 NOT NULL
        );
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_MigrationPlans_Name' AND object_id = OBJECT_ID('rpt.MigrationPlans'))
            CREATE UNIQUE INDEX UX_MigrationPlans_Name ON rpt.MigrationPlans (Name);
        """,
        """
        IF OBJECT_ID('rpt.MigrationRuns') IS NULL
        CREATE TABLE rpt.MigrationRuns (
            Id              UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_MigrationRuns PRIMARY KEY,
            PlanName        NVARCHAR(100) NULL,
            PlanJson        NVARCHAR(MAX) NOT NULL,
            PlanHash        NVARCHAR(40) NULL,
            Mode            NVARCHAR(10) NULL,
            DryRun          BIT NOT NULL CONSTRAINT DF_MigrationRuns_DryRun DEFAULT 0,
            State           NVARCHAR(20) NULL,
            CreatedBy       NVARCHAR(100) NULL,
            CreatedUtc      DATETIME2 NOT NULL,
            ApprovedBy      NVARCHAR(100) NULL,
            ApprovedUtc     DATETIME2 NULL,
            ApprovedHash    NVARCHAR(40) NULL,
            AllowDeletes    BIT NOT NULL CONSTRAINT DF_MigrationRuns_AllowDeletes DEFAULT 0,
            StartedUtc      DATETIME2 NULL,
            FinishedUtc     DATETIME2 NULL,
            CancelRequested BIT NOT NULL CONSTRAINT DF_MigrationRuns_Cancel DEFAULT 0,
            Error           NVARCHAR(2000) NULL,
            ReportJson      NVARCHAR(MAX) NULL,
            PreflightJson   NVARCHAR(MAX) NULL,
            ScriptDir       NVARCHAR(500) NULL,
            JobId           NVARCHAR(60) NULL
        );
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MigrationRuns_CreatedUtc' AND object_id = OBJECT_ID('rpt.MigrationRuns'))
            CREATE INDEX IX_MigrationRuns_CreatedUtc ON rpt.MigrationRuns (CreatedUtc);
        """,
        """
        IF OBJECT_ID('rpt.MigrationRunTables') IS NULL
        CREATE TABLE rpt.MigrationRunTables (
            Id           INT IDENTITY(1,1) CONSTRAINT PK_MigrationRunTables PRIMARY KEY,
            RunId        UNIQUEIDENTIFIER NOT NULL,
            TableName    NVARCHAR(260) NOT NULL,
            State        NVARCHAR(12) NULL,
            RowsRead     BIGINT NOT NULL CONSTRAINT DF_MRT_Read DEFAULT 0,
            RowsInserted BIGINT NOT NULL CONSTRAINT DF_MRT_Ins DEFAULT 0,
            RowsUpdated  BIGINT NOT NULL CONSTRAINT DF_MRT_Upd DEFAULT 0,
            RowsSkipped  BIGINT NOT NULL CONSTRAINT DF_MRT_Skip DEFAULT 0,
            RowsDeleted  BIGINT NOT NULL CONSTRAINT DF_MRT_Del DEFAULT 0,
            Batches      INT NOT NULL CONSTRAINT DF_MRT_Batches DEFAULT 0,
            Retries      INT NOT NULL CONSTRAINT DF_MRT_Retries DEFAULT 0,
            LastKeyJson  NVARCHAR(2000) NULL,
            UpperBound   NVARCHAR(200) NULL,
            LowerBound   NVARCHAR(200) NULL,
            TotalRows    BIGINT NULL,
            BatchSize    INT NOT NULL CONSTRAINT DF_MRT_Size DEFAULT 0,
            Error        NVARCHAR(2000) NULL,
            StartedUtc   DATETIME2 NULL,
            FinishedUtc  DATETIME2 NULL
        );
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_MigrationRunTables_Run' AND object_id = OBJECT_ID('rpt.MigrationRunTables'))
            CREATE UNIQUE INDEX UX_MigrationRunTables_Run ON rpt.MigrationRunTables (RunId, TableName);
        """,
        """
        IF OBJECT_ID('rpt.MigrationRunLogs') IS NULL
        CREATE TABLE rpt.MigrationRunLogs (
            Id        BIGINT IDENTITY(1,1) CONSTRAINT PK_MigrationRunLogs PRIMARY KEY,
            RunId     UNIQUEIDENTIFIER NOT NULL,
            AtUtc     DATETIME2 NOT NULL,
            Level     NVARCHAR(10) NULL,
            TableName NVARCHAR(260) NULL,
            Message   NVARCHAR(2000) NOT NULL
        );
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MigrationRunLogs_Run' AND object_id = OBJECT_ID('rpt.MigrationRunLogs'))
            CREATE INDEX IX_MigrationRunLogs_Run ON rpt.MigrationRunLogs (RunId, Id);
        """,
        """
        IF OBJECT_ID('rpt.MigrationWatermarks') IS NULL
        CREATE TABLE rpt.MigrationWatermarks (
            Id         INT IDENTITY(1,1) CONSTRAINT PK_MigrationWatermarks PRIMARY KEY,
            Scope      NVARCHAR(400) NOT NULL,
            TableName  NVARCHAR(260) NOT NULL,
            Kind       NVARCHAR(20) NULL,
            Value      NVARCHAR(200) NOT NULL,
            UpdatedUtc DATETIME2 NOT NULL
        );
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_MigrationWatermarks_Scope' AND object_id = OBJECT_ID('rpt.MigrationWatermarks'))
            CREATE UNIQUE INDEX UX_MigrationWatermarks_Scope ON rpt.MigrationWatermarks (Scope, TableName);
        """,
        """
        IF OBJECT_ID('rpt.EtlRelationships') IS NULL
        CREATE TABLE rpt.EtlRelationships (
            Id INT IDENTITY(1,1) CONSTRAINT PK_EtlRelationships PRIMARY KEY,
            Scope NVARCHAR(256) NOT NULL, ChildTable NVARCHAR(260) NOT NULL, ChildColumns NVARCHAR(1000) NOT NULL, ParentTable NVARCHAR(260) NOT NULL, ParentColumns NVARCHAR(1000) NOT NULL,
            Status NVARCHAR(12) NOT NULL, Kind NVARCHAR(12) NOT NULL, Note NVARCHAR(500) NULL, DecidedBy NVARCHAR(100) NULL, DecidedUtc DATETIME2 NOT NULL
        );
        """,
        """
        IF OBJECT_ID('rpt.EtlKeyProfiles') IS NULL
        CREATE TABLE rpt.EtlKeyProfiles (
            Id INT IDENTITY(1,1) CONSTRAINT PK_EtlKeyProfiles PRIMARY KEY,
            Scope NVARCHAR(256) NOT NULL, TableName NVARCHAR(260) NOT NULL, Columns NVARCHAR(1000) NOT NULL, DecidedBy NVARCHAR(100) NULL, DecidedUtc DATETIME2 NOT NULL
        );
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_EtlKeyProfiles' AND object_id = OBJECT_ID('rpt.EtlKeyProfiles'))
            CREATE UNIQUE INDEX UX_EtlKeyProfiles ON rpt.EtlKeyProfiles (Scope, TableName);
        """,
        """
        IF OBJECT_ID('rpt.EtlMappingProfiles') IS NULL
        CREATE TABLE rpt.EtlMappingProfiles (
            Id INT IDENTITY(1,1) CONSTRAINT PK_EtlMappingProfiles PRIMARY KEY,
            Name NVARCHAR(100) NOT NULL, ProfileJson NVARCHAR(MAX) NOT NULL, UpdatedBy NVARCHAR(100) NULL, UpdatedUtc DATETIME2 NOT NULL
        );
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_EtlMappingProfiles_Name' AND object_id = OBJECT_ID('rpt.EtlMappingProfiles'))
            CREATE UNIQUE INDEX UX_EtlMappingProfiles_Name ON rpt.EtlMappingProfiles (Name);
        """,
        """
        IF OBJECT_ID('rpt.EtlVerificationRuns') IS NULL
        CREATE TABLE rpt.EtlVerificationRuns (
            Id INT IDENTITY(1,1) CONSTRAINT PK_EtlVerificationRuns PRIMARY KEY,
            Source NVARCHAR(400) NOT NULL, Destination NVARCHAR(400) NOT NULL, Mode NVARCHAR(12) NOT NULL, Tables INT NOT NULL, Mismatches INT NOT NULL,
            ResultJson NVARCHAR(MAX) NOT NULL, RunBy NVARCHAR(100) NULL, RunUtc DATETIME2 NOT NULL
        );
        """,
        """
        IF OBJECT_ID('rpt.EtlCsvImports') IS NULL
        CREATE TABLE rpt.EtlCsvImports (
            Id INT IDENTITY(1,1) CONSTRAINT PK_EtlCsvImports PRIMARY KEY,
            FileName NVARCHAR(260) NOT NULL, FileBytes BIGINT NOT NULL, FileSha256 NVARCHAR(64) NOT NULL, Destination NVARCHAR(400) NOT NULL, TableName NVARCHAR(260) NOT NULL,
            State NVARCHAR(12) NOT NULL, TotalRows BIGINT NOT NULL, ValidRows BIGINT NOT NULL, RejectedRows BIGINT NOT NULL, InsertedRows BIGINT NOT NULL, FailedRows BIGINT NOT NULL,
            DestinationCount BIGINT NULL, DurationMs INT NOT NULL, SecurityResult NVARCHAR(400) NOT NULL, ResultJson NVARCHAR(MAX) NULL, TempPath NVARCHAR(500) NULL,
            ImportedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL
        );
        """,
        """
        IF OBJECT_ID('rpt.EtlSettings') IS NULL
        CREATE TABLE rpt.EtlSettings (Id INT IDENTITY(1,1) CONSTRAINT PK_EtlSettings PRIMARY KEY, SettingsJson NVARCHAR(MAX) NOT NULL, UpdatedBy NVARCHAR(100) NULL, UpdatedUtc DATETIME2 NOT NULL);
        """,
        """
        IF OBJECT_ID('rpt.EtlSchedules') IS NULL
        CREATE TABLE rpt.EtlSchedules (
            Id INT IDENTITY(1,1) CONSTRAINT PK_EtlSchedules PRIMARY KEY,
            Name NVARCHAR(100) NOT NULL, PlanId INT NOT NULL, Cron NVARCHAR(100) NOT NULL, TimeZoneId NVARCHAR(100) NOT NULL, Enabled BIT NOT NULL,
            ApprovedBy NVARCHAR(100) NULL, ApprovedUtc DATETIME2 NULL, ApprovedHash NVARCHAR(40) NULL, LastRunId UNIQUEIDENTIFIER NULL, LastRunUtc DATETIME2 NULL, LastState NVARCHAR(20) NULL
        );
        """,
        """
        IF OBJECT_ID('rpt.MigrationModules') IS NULL
        CREATE TABLE rpt.MigrationModules (
            Id             INT IDENTITY(1,1) CONSTRAINT PK_MigrationModules PRIMARY KEY,
            Name           NVARCHAR(80) NOT NULL,
            DefinitionJson NVARCHAR(MAX) NOT NULL,
            UpdatedBy      NVARCHAR(100) NULL,
            UpdatedUtc     DATETIME2 NOT NULL
        );
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_MigrationModules_Name' AND object_id = OBJECT_ID('rpt.MigrationModules'))
            CREATE UNIQUE INDEX UX_MigrationModules_Name ON rpt.MigrationModules (Name);
        """,
        """
        IF OBJECT_ID('rpt.ToolkitTabs') IS NULL
        CREATE TABLE rpt.ToolkitTabs (
            Id         INT IDENTITY(1,1) CONSTRAINT PK_ToolkitTabs PRIMARY KEY,
            Name       NVARCHAR(60) NOT NULL,
            Kind       NVARCHAR(10) NOT NULL,
            Sort       INT NOT NULL CONSTRAINT DF_ToolkitTabs_Sort DEFAULT 0,
            CreatedUtc DATETIME2 NOT NULL,
            CreatedBy  NVARCHAR(100) NULL
        );
        """,
        """
        IF OBJECT_ID('rpt.ToolkitQueries') IS NULL
        BEGIN
            CREATE TABLE rpt.ToolkitQueries (
                Id          INT IDENTITY(1,1) CONSTRAINT PK_ToolkitQueries PRIMARY KEY,
                TabId       INT NOT NULL,
                Category    NVARCHAR(80) NOT NULL,
                Title       NVARCHAR(200) NOT NULL,
                Description NVARCHAR(1000) NULL,
                [Sql]       NVARCHAR(MAX) NULL,
                Url         NVARCHAR(1000) NULL,
                Scope       NVARCHAR(10) NOT NULL CONSTRAINT DF_ToolkitQueries_Scope DEFAULT 'any',
                Source      NVARCHAR(120) NULL,
                CreatedUtc  DATETIME2 NOT NULL,
                UpdatedUtc  DATETIME2 NOT NULL,
                UpdatedBy   NVARCHAR(100) NULL
            );
            CREATE INDEX IX_ToolkitQueries_Tab ON rpt.ToolkitQueries (TabId, Title);
        END
        """,
        """
        IF OBJECT_ID('rpt.VaultServers') IS NULL
        CREATE TABLE rpt.VaultServers (
            Id                INT IDENTITY(1,1) CONSTRAINT PK_VaultServers PRIMARY KEY,
            Sheet             NVARCHAR(30)  NOT NULL,
            Name              NVARCHAR(100) NOT NULL,
            Host              NVARCHAR(200) NOT NULL,
            DatabaseName      NVARCHAR(128) NULL,
            UserName          NVARCHAR(128) NULL,
            PasswordProtected NVARCHAR(MAX) NULL,
            Environment       NVARCHAR(40)  NULL,
            Notes             NVARCHAR(2000) NULL,
            AllowChanges      BIT NOT NULL CONSTRAINT DF_VaultServers_Allow DEFAULT 0,
            TrustCert         BIT NOT NULL CONSTRAINT DF_VaultServers_Trust DEFAULT 1,
            CreatedUtc        DATETIME2 NOT NULL,
            UpdatedUtc        DATETIME2 NOT NULL,
            UpdatedBy         NVARCHAR(100) NULL
        );
        """,
        """
        IF OBJECT_ID('rpt.VaultGrants') IS NULL
        BEGIN
            CREATE TABLE rpt.VaultGrants (
                Id         INT IDENTITY(1,1) CONSTRAINT PK_VaultGrants PRIMARY KEY,
                UserName   NVARCHAR(100) NOT NULL,
                CanRun     BIT NOT NULL CONSTRAINT DF_VaultGrants_Run DEFAULT 0,
                CanReveal  BIT NOT NULL CONSTRAINT DF_VaultGrants_Reveal DEFAULT 0,
                Sheets     NVARCHAR(300) NULL,
                GrantedBy  NVARCHAR(100) NULL,
                UpdatedUtc DATETIME2 NOT NULL
            );
            CREATE UNIQUE INDEX UX_VaultGrants_User ON rpt.VaultGrants (UserName);
        END
        """,
        """
        IF OBJECT_ID('rpt.DataProtectionKeys') IS NULL
        CREATE TABLE rpt.DataProtectionKeys (
            Id           INT IDENTITY(1,1) CONSTRAINT PK_DataProtectionKeys PRIMARY KEY,
            FriendlyName NVARCHAR(MAX) NULL,
            Xml          NVARCHAR(MAX) NULL
        );
        """
    };

    public static async Task EnsureSchemaAsync(string connectionString, ILogger logger)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        // Two passes: the upgrade statements for a column sit before some CREATE TABLE statements, so on a brand-new database the first pass creates the old shape of a
        // table and the second adds the newer columns. Every statement is idempotent, so on an up-to-date database the second pass changes nothing.
        for (var pass = 0; pass < 2; pass++)
            foreach (var sql in Statements)
            {
                await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
                await cmd.ExecuteNonQueryAsync();
            }
        await DbaMigrations.ApplyAsync(conn, logger);   // versioned migrations (DBA Intelligence and everything after it)
        logger.LogInformation("Scheduler schema verified in database {Database}.", conn.Database);
    }
}





