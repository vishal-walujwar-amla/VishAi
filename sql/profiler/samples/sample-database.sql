/*
  Sample database for trying the SQL Profiler, SP Diagnostics and the fix workflow end to end.
  Creates the objects in the CURRENT database (create two databases, e.g. ProfDemo (label it Production or Staging)
  and ProfDemoCopy (label it Test), and run this script in both so the test copy has the same procedure versions).
  Every procedure carries a deliberate, catalogued problem; the comments say which rule should find it.
*/
SET NOCOUNT ON;
IF OBJECT_ID('dbo.Orders') IS NULL
BEGIN
    CREATE TABLE dbo.Customers (CustomerId int NOT NULL PRIMARY KEY, Code varchar(20) NOT NULL, Name nvarchar(100) NOT NULL);
    CREATE TABLE dbo.Orders (OrderId int NOT NULL PRIMARY KEY, CustomerId int NOT NULL, OrderDate datetime2 NOT NULL, Total decimal(10,2) NOT NULL);
    CREATE INDEX IX_Orders_Date ON dbo.Orders (OrderDate);
    CREATE INDEX IX_Orders_Customer ON dbo.Orders (CustomerId);
    CREATE INDEX IX_Orders_Customer_Date ON dbo.Orders (CustomerId, OrderDate);   -- SPM001: IX_Orders_Customer is a left prefix of this one
    CREATE UNIQUE INDEX UX_Customers_Code ON dbo.Customers (Code);
    INSERT dbo.Customers SELECT n, 'C' + CAST(n AS varchar(10)), N'Customer ' + CAST(n AS nvarchar(10)) FROM (SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) n FROM sys.all_objects) x;
    INSERT dbo.Orders SELECT n, 1 + n % 200, DATEADD(hour, n * 7, '2024-01-01'), n % 500 FROM (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
END
GO
-- SPD001 (no SET NOCOUNT ON) and SPD002 (YEAR() on an indexed column): both have an automated, AST-based candidate.
CREATE OR ALTER PROCEDURE dbo.usp_OrdersByYear @Year int
AS
BEGIN
    SELECT o.OrderId, o.CustomerId, o.Total FROM dbo.Orders o WHERE YEAR(o.OrderDate) = @Year ORDER BY o.OrderId;
END
GO
-- SPD004: nvarchar parameter against a varchar column (implicit conversion). Manual fix: convert the parameter, keep the contract.
CREATE OR ALTER PROCEDURE dbo.usp_CustomerByCode @Code nvarchar(20)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT c.CustomerId, c.Name FROM dbo.Customers c WHERE c.Code = @Code;
END
GO
-- SPD008: catch-all predicate (parameter sensitivity). Manual.
CREATE OR ALTER PROCEDURE dbo.usp_SearchOrders @CustomerId int = NULL, @From datetime2 = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT o.OrderId, o.Total FROM dbo.Orders o
    WHERE (o.CustomerId = @CustomerId OR @CustomerId IS NULL) AND (o.OrderDate >= @From OR @From IS NULL);
END
GO
-- Nested call: usp_CustomerSummary calls usp_OrdersForCustomer. Captured together it is ONE invocation with a nested call.
CREATE OR ALTER PROCEDURE dbo.usp_OrdersForCustomer @CustomerId int
AS
BEGIN
    SET NOCOUNT ON;
    SELECT o.OrderId, o.OrderDate, o.Total FROM dbo.Orders o WHERE o.CustomerId = @CustomerId;
END
GO
CREATE OR ALTER PROCEDURE dbo.usp_CustomerSummary @CustomerId int
AS
BEGIN
    SET NOCOUNT ON;
    SELECT c.Name FROM dbo.Customers c WHERE c.CustomerId = @CustomerId;
    EXEC dbo.usp_OrdersForCustomer @CustomerId;
END
GO
-- SPE002: fails for a negative id (shows failed calls with the error in the profiler).
CREATE OR ALTER PROCEDURE dbo.usp_GetOrder @OrderId int
AS
BEGIN
    SET NOCOUNT ON;
    IF @OrderId < 0 THROW 50010, 'Order id must be positive.', 1;
    SELECT o.* FROM dbo.Orders o WHERE o.OrderId = @OrderId;
END
GO
-- Slow on purpose: called with a 1-second client timeout by the sample workload, it shows as Cancelled.
CREATE OR ALTER PROCEDURE dbo.usp_SlowReport
AS
BEGIN
    SET NOCOUNT ON;
    WAITFOR DELAY '00:00:03';
    SELECT COUNT(*) AS n FROM dbo.Orders;
END
GO
