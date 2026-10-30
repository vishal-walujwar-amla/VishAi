CREATE TABLE [rpt].[Site24x7Snapshots] (
    [Id]              BIGINT          IDENTITY (1, 1) NOT NULL,
    [CollectedUtc]    DATETIME2 (7)   NOT NULL,
    [Period]          INT             NOT NULL,
    [Ok]              BIT             NOT NULL,
    [Error]           NVARCHAR (1000) NULL,
    [MonitorCount]    INT             NOT NULL,
    [DownCount]       INT             NOT NULL,
    [AvgAvailability] FLOAT (53)      NULL,
    [Json]            NVARCHAR (MAX)  NULL,
    CONSTRAINT [PK_Site24x7Snapshots] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_Site24x7Snapshots_Collected]
    ON [rpt].[Site24x7Snapshots]([CollectedUtc] ASC);


GO

