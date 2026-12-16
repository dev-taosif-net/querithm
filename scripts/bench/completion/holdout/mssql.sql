SELECT TOP 10 OrderNo AS no, Status FROM Sales.Orders WHERE Status = 'x' ORDER BY OrderNo

SELECT TOP (10) Status AS s FROM Sales.Orders

SELECT TOP 10 PERCENT Status AS s FROM Sales.Orders ORDER BY Status

SELECT TOP 10 WITH TIES * FROM Sales.Orders ORDER BY Status

SELECT TOP 10 WITH TIES OrderNo AS n FROM Sales.Orders ORDER BY Status

SELECT TOP 5 * FROM Sales.Orders WITH (NOLOCK) WHERE Status = 'x'

SELECT DISTINCT TOP 5 Status FROM Sales.Orders

SELECT PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY TotalAmount) OVER (PARTITION BY Status) AS med FROM Sales.Orders

SELECT STRING_AGG(Status, ',') WITHIN GROUP (ORDER BY Status DESC) AS s FROM Sales.Orders GROUP BY CustomerId

SELECT FIRST_VALUE(Status) IGNORE NULLS OVER (ORDER BY Id) AS f FROM Sales.Orders

SELECT Status, SUM(TotalAmount) FROM Sales.Orders GROUP BY GROUPING SETS ((Status), (CustomerId), ()) ORDER BY Status

SELECT Status, SUM(TotalAmount) FROM Sales.Orders GROUP BY ROLLUP (Status, CustomerId) HAVING SUM(TotalAmount) > 1

SELECT Status FROM Sales.Orders GROUP BY Status WITH ROLLUP ORDER BY Status

SELECT Id FROM Sales.Orders ORDER BY Id OFFSET 10 ROWS FETCH NEXT 5 ROWS ONLY OPTION (RECOMPILE)

SELECT Id FROM Sales.Orders ORDER BY Id DESC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY

SELECT Id FROM Sales.Orders WHERE Status = 'x' OPTION (MAXDOP 1)

SELECT Id, Status FROM Sales.Orders FOR JSON PATH, ROOT('orders')

SELECT Id, Status FROM Sales.Orders WHERE Id = 1 ORDER BY Id FOR JSON AUTO

SELECT STUFF((SELECT ',' + Status FROM Sales.Orders o WHERE o.Id = c.Id FOR XML PATH('')), 1, 1, '') AS s FROM Customers c

SELECT j.id FROM Sales.Orders o CROSS APPLY OPENJSON(o.Notes) WITH (id INT '$.id', name NVARCHAR(50) '$.name') AS j WHERE j.id = 1

SELECT JSON_VALUE(Notes, '$.a') AS a FROM Sales.Orders WHERE ISJSON(Notes) = 1 AND JSON_VALUE(Notes, '$.b') IS NOT NULL

SELECT o.Id FROM Sales.Orders o INNER HASH JOIN Customers c ON c.Id = o.CustomerId

SELECT o.Id FROM Sales.Orders AS o LEFT LOOP JOIN Customers AS c ON c.Id = o.CustomerId

SELECT * FROM Sales.Orders FOR SYSTEM_TIME AS OF '2026-01-01' AS o WHERE o.Id = 1

MERGE INTO Customers AS t USING Employees AS s ON t.Id = s.Id WHEN MATCHED AND s.Email IS NOT NULL THEN UPDATE SET t.Email = s.Email WHEN NOT MATCHED BY TARGET THEN INSERT (Email) VALUES (s.Email) WHEN NOT MATCHED BY SOURCE THEN DELETE OUTPUT $action, inserted.Id

MERGE Customers WITH (HOLDLOCK) AS t USING (SELECT Id, Email FROM Employees WHERE Id > 1) AS s ON (t.Id = s.Id) WHEN MATCHED THEN DELETE

INSERT INTO Customers (Email) OUTPUT inserted.Id, inserted.Email INTO @ids VALUES ('x')

INSERT Customers (Email) SELECT Email FROM Employees

INSERT INTO Customers DEFAULT VALUES

UPDATE c SET c.Email = e.Email FROM Customers c INNER JOIN Employees e ON e.Id = c.Id WHERE e.Email IS NOT NULL

UPDATE TOP (10) Customers SET Email = 'x' OUTPUT deleted.Email, inserted.Email WHERE Id = 1

UPDATE Customers SET Email = NULL, Phone = DEFAULT WHERE Id = 1

DELETE TOP (10) FROM Customers WHERE Id = 1

DELETE c FROM Customers c JOIN Employees e ON e.Id = c.Id WHERE e.Id = 1

DELETE FROM Customers OUTPUT deleted.Id WHERE Id = 1

IF EXISTS (SELECT 1 FROM Customers WHERE Id = 1) BEGIN UPDATE Customers SET Email = 'x' WHERE Id = 1 END ELSE BEGIN INSERT INTO Customers (Email) VALUES ('x') END

IF @a > 1 AND @b IS NULL SELECT Id FROM Customers ELSE PRINT 'x'

IF OBJECT_ID('t') IS NOT NULL DROP TABLE Customers

DECLARE @i INT = 0
WHILE @i < 10 AND @i <> 5
BEGIN
  SET @i = @i + 1
  IF @i = 5 BREAK
  ELSE CONTINUE
END

DECLARE @t TABLE (Id INT PRIMARY KEY, Name NVARCHAR(50) NULL)
INSERT INTO @t (Id) SELECT Id FROM Customers
SELECT * FROM @t

DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT Id FROM Customers WHERE Id > 1 ORDER BY Id
OPEN c
FETCH NEXT FROM c INTO @id
WHILE @@FETCH_STATUS = 0
BEGIN
  PRINT @id
  FETCH NEXT FROM c INTO @id
END
CLOSE c
DEALLOCATE c

CREATE PROCEDURE dbo.p1 @a INT, @b NVARCHAR(20) = NULL AS
BEGIN
  SET NOCOUNT ON
  BEGIN TRY
    BEGIN TRAN
    UPDATE Customers SET Email = @b WHERE Id = @a
    COMMIT
  END TRY
  BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK
    THROW
  END CATCH
END

CREATE OR ALTER PROCEDURE dbo.p2 AS
BEGIN
  BEGIN TRY
    BEGIN TRANSACTION;
    DELETE FROM Customers WHERE Id = 1;
    COMMIT TRANSACTION;
  END TRY
  BEGIN CATCH
    ROLLBACK TRANSACTION;
  END CATCH
END

CREATE FUNCTION dbo.f1 (@a INT) RETURNS INT AS BEGIN DECLARE @r INT SELECT @r = COUNT(*) FROM Customers WHERE Id = @a RETURN @r END

CREATE FUNCTION dbo.f2 (@a INT) RETURNS TABLE AS RETURN (SELECT Id FROM Customers WHERE Id = @a)

CREATE TRIGGER tr1 ON Customers AFTER INSERT, UPDATE AS BEGIN SET NOCOUNT ON IF UPDATE(Email) INSERT INTO Employees (Email) SELECT i.Email FROM inserted i LEFT JOIN deleted d ON d.Id = i.Id WHERE d.Id IS NULL END

CREATE TRIGGER tr2 ON Customers INSTEAD OF DELETE AS UPDATE Customers SET Email = 'x' FROM Customers c JOIN deleted d ON d.Id = c.Id

CREATE INDEX ix3 ON Sales.Orders (Status) INCLUDE (TotalAmount, CustomerId) WHERE Status = 'open' AND Id > 1 WITH (ONLINE = ON)

CREATE UNIQUE NONCLUSTERED INDEX ix4 ON Sales.Orders (Status DESC, Id ASC) WHERE Status IS NOT NULL

CREATE TABLE dbo.t2 (Id INT IDENTITY(1, 1) NOT NULL CONSTRAINT pk PRIMARY KEY CLUSTERED (Id DESC), Total AS (Qty * Price) PERSISTED, Created DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()), INDEX ixa NONCLUSTERED (Total))

ALTER TABLE Sales.Orders ADD CONSTRAINT ck CHECK (Status IN ('a', 'b') AND TotalAmount > 0)

ALTER TABLE Sales.Orders ALTER COLUMN Status NVARCHAR(40) NOT NULL

GRANT SELECT, INSERT ON Sales.Orders TO reader WITH GRANT OPTION

GRANT INSERT ON SCHEMA::Sales TO reader

DENY UPDATE ON Sales.Orders TO reader

SET TRANSACTION ISOLATION LEVEL READ COMMITTED

SET IDENTITY_INSERT Customers ON

EXEC Sales.uspShipOrder @OrderId = 1, @CarrierId = NULL

SELECT Id, Status INTO #tmp FROM Sales.Orders WHERE Id = 1 SELECT * FROM #tmp WHERE Id = 1

SELECT Status, [open], [closed] FROM (SELECT Status, Id, CustomerId FROM Sales.Orders) s PIVOT (COUNT(Id) FOR Status IN ([open], [closed])) AS p WHERE [open] > 1 ORDER BY Status

SELECT Id, Offset, Name FROM Products WHERE Offset > 1 ORDER BY Offset DESC

SELECT Id, Output, Status FROM Products

SELECT IIF(Status = 'a' AND Id > 1, 1, 0) AS f, CHOOSE(1, 'a', 'b') AS g FROM Sales.Orders

SELECT TRY_CAST(Status AS INT) AS i, CONVERT(VARCHAR(10), PlacedAt, 120) AS d, TRY_CONVERT(INT, Status) AS t, PARSE(Status AS DATE) AS q FROM Sales.Orders

SELECT PlacedAt AT TIME ZONE 'UTC' AS utc FROM Sales.Orders WHERE PlacedAt AT TIME ZONE 'UTC' > '2026-01-01' AND Id = 1

SELECT Name COLLATE Latin1_General_CI_AS AS n FROM Customers ORDER BY Name COLLATE Latin1_General_CI_AS DESC

SELECT Id FROM Customers WHERE FirstName IS DISTINCT FROM LastName AND Id = 1

SELECT SUM(TotalAmount) OVER w AS s FROM Sales.Orders WINDOW w AS (PARTITION BY Status ORDER BY Id) ORDER BY s

SELECT Id FROM Customers EXCEPT SELECT CustomerId FROM Sales.Orders INTERSECT SELECT Id FROM Employees

SELECT @x = Id, @y = Email FROM Customers WHERE Id = 1

WITH d AS (SELECT Id, ROW_NUMBER() OVER (PARTITION BY Email ORDER BY Id) AS rn FROM Customers) DELETE FROM d WHERE rn > 1

BEGIN TRAN UPDATE Customers SET Email = 'x' WHERE Id = 1 COMMIT TRAN

SELECT c.Id FROM Customers c OUTER APPLY (SELECT TOP 1 o.Id FROM Sales.Orders o WHERE o.CustomerId = c.Id ORDER BY o.PlacedAt DESC) last WHERE last.Id IS NULL

CREATE VIEW dbo.v2 WITH SCHEMABINDING AS SELECT Id FROM dbo.Customers WHERE Id > 1 WITH CHECK OPTION

SELECT COUNT (*) OVER (PARTITION BY Status) AS c FROM Sales.Orders

SELECT o.Id FROM Sales.Orders o TABLESAMPLE (10 PERCENT) WHERE o.Id > 1

SELECT Id FROM Customers WHERE Id > ALL (SELECT Id FROM Employees) OR Id = ANY (SELECT Id FROM Employees)

SELECT o.Id FROM Sales.Orders o LEFT JOIN Customers c JOIN Employees e ON e.Id = c.Id ON c.Id = o.CustomerId
