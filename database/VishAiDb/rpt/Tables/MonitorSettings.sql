CREATE TABLE [rpt].[MonitorSettings] (
    [Id]         INT            NOT NULL,
    [Json]       NVARCHAR (MAX) NOT NULL,
    [UpdatedUtc] DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_MonitorSettings] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

