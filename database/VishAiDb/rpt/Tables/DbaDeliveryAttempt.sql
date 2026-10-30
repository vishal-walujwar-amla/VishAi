CREATE TABLE [rpt].[DbaDeliveryAttempt] (
    [Id]                BIGINT          IDENTITY (1, 1) NOT NULL,
    [OutboxId]          BIGINT          NOT NULL,
    [AttemptedUtc]      DATETIME2 (7)   NOT NULL,
    [Success]           BIT             NOT NULL,
    [DurationMs]        INT             NOT NULL,
    [Error]             NVARCHAR (1500) NULL,
    [ProviderMessageId] NVARCHAR (200)  NULL,
    CONSTRAINT [PK_DbaDeliveryAttempt] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_DbaDeliveryAttempt]
    ON [rpt].[DbaDeliveryAttempt]([OutboxId] ASC);


GO

