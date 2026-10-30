CREATE TABLE [rpt].[EtlVerificationRuns] (
    [Id]          INT            IDENTITY (1, 1) NOT NULL,
    [Source]      NVARCHAR (400) NOT NULL,
    [Destination] NVARCHAR (400) NOT NULL,
    [Mode]        NVARCHAR (12)  NOT NULL,
    [Tables]      INT            NOT NULL,
    [Mismatches]  INT            NOT NULL,
    [ResultJson]  NVARCHAR (MAX) NOT NULL,
    [RunBy]       NVARCHAR (100) NULL,
    [RunUtc]      DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_EtlVerificationRuns] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

