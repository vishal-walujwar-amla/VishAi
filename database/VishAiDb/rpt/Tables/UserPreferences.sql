CREATE TABLE [rpt].[UserPreferences] (
    [Id]         BIGINT         IDENTITY (1, 1) NOT NULL,
    [UserName]   NVARCHAR (100) NOT NULL,
    [Key]        NVARCHAR (100) NOT NULL,
    [Json]       NVARCHAR (MAX) NOT NULL,
    [UpdatedUtc] DATETIME2 (7)  NOT NULL,
    CONSTRAINT [PK_UserPreferences] PRIMARY KEY CLUSTERED ([Id] ASC)
);


GO

CREATE UNIQUE NONCLUSTERED INDEX [UX_UserPreferences]
    ON [rpt].[UserPreferences]([UserName] ASC, [Key] ASC);


GO

