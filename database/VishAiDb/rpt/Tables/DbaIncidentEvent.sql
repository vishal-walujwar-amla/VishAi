CREATE TABLE [rpt].[DbaIncidentEvent] (
    [Id]         BIGINT          IDENTITY (1, 1) NOT NULL,
    [IncidentId] BIGINT          NOT NULL,
    [AtUtc]      DATETIME2 (7)   NOT NULL,
    [Kind]       NVARCHAR (30)   NOT NULL,
    [By]         NVARCHAR (100)  NULL,
    [Text]       NVARCHAR (1500) NULL,
    CONSTRAINT [PK_DbaIncidentEvent] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE NONCLUSTERED INDEX [IX_DbaIncidentEvent]
    ON [rpt].[DbaIncidentEvent]([IncidentId] ASC, [AtUtc] ASC);


GO

