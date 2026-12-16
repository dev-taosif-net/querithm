-- the newest orders with who placed them
SELECT TOP 50 o.OrderNo, o.PlacedAt, c.FirstName, c.LastName, o.TotalAmount
FROM Sales.Orders o
JOIN dbo.Customers c ON o.CustomerId = c.Id
WHERE o.Status = 'open'
ORDER BY o.PlacedAt DESC;

-- order lines with product and brand
SELECT oi.OrderId, oi.[LineNo], p.Sku, p.Name, b.Name AS BrandName, oi.Quantity * oi.UnitPrice AS LineTotal
FROM Sales.OrderItems oi
INNER JOIN dbo.Products p ON oi.ProductId = p.Id
LEFT JOIN dbo.Brands b ON p.BrandId = b.Id
WHERE oi.Quantity > 10;

-- monthly revenue per channel
SELECT YEAR(o.PlacedAt) AS OrderYear, MONTH(o.PlacedAt) AS OrderMonth, ch.Name, SUM(o.TotalAmount) AS Revenue
FROM Sales.Orders o
JOIN Sales.SalesChannels ch ON ch.Id = o.ChannelId
WHERE o.PlacedAt >= DATEADD(YEAR, -1, GETDATE())
GROUP BY YEAR(o.PlacedAt), MONTH(o.PlacedAt), ch.Name
HAVING SUM(o.TotalAmount) > 1000
ORDER BY OrderYear, OrderMonth;

-- the last order of every customer
SELECT c.CustomerNo, c.Email, latest.OrderNo, latest.PlacedAt
FROM dbo.Customers c
OUTER APPLY (
    SELECT TOP 1 ord.OrderNo, ord.PlacedAt
    FROM Sales.Orders ord
    WHERE ord.CustomerId = c.Id
    ORDER BY ord.PlacedAt DESC
) latest
WHERE c.Status = 'active';

-- rank products inside their category
WITH ranked AS (
    SELECT p.Id, p.Name, p.CategoryId, p.ListPrice,
           ROW_NUMBER() OVER (PARTITION BY p.CategoryId ORDER BY p.ListPrice DESC) AS PriceRank
    FROM dbo.Products p
    WHERE p.Status = 'active'
)
SELECT r.Name, cat.Name AS CategoryName, r.ListPrice
FROM ranked r
JOIN dbo.ProductCategories cat ON cat.Id = r.CategoryId
WHERE r.PriceRank <= 3;

-- customers without an order this year
SELECT c.Id, c.FirstName, c.LastName
FROM dbo.Customers c
WHERE NOT EXISTS (
    SELECT 1 FROM Sales.Orders o WHERE o.CustomerId = c.Id AND o.PlacedAt >= '2026-01-01'
);

-- the reporting line of an employee
WITH chain AS (
    SELECT e.Id, e.ManagerId, e.LastName, 0 AS Depth
    FROM HR.Employees e
    WHERE e.EmployeeNo = 'E-1042'
    UNION ALL
    SELECT m.Id, m.ManagerId, m.LastName, chain.Depth + 1
    FROM HR.Employees m
    JOIN chain ON chain.ManagerId = m.Id
)
SELECT LastName, Depth FROM chain OPTION (MAXRECURSION 20);

-- raise the price of one brand
UPDATE p
SET p.ListPrice = p.ListPrice * 1.05, p.UpdatedAt = SYSUTCDATETIME()
FROM dbo.Products p
JOIN dbo.Brands b ON b.Id = p.BrandId
WHERE b.Name = 'Fjordline' AND p.Status = 'active';

-- copy paid invoices into the ledger
INSERT INTO Finance.LedgerEntries (AccountId, InvoiceId, PostedOn, Debit, Credit)
SELECT acc.Id, inv.Id, CAST(inv.PaidAt AS DATE), inv.TotalAmount, 0
FROM Finance.Invoices inv
CROSS JOIN Finance.LedgerAccounts acc
WHERE inv.Status = 'paid' AND acc.Code = '1200';

-- merge counted stock
MERGE INTO Warehouse.StockLevels AS tgt
USING (SELECT WarehouseId, ProductId, SUM(Counted) AS Counted FROM Warehouse.StockCounts GROUP BY WarehouseId, ProductId) AS src
ON tgt.WarehouseId = src.WarehouseId AND tgt.ProductId = src.ProductId
WHEN MATCHED THEN UPDATE SET OnHand = src.Counted, UpdatedAt = SYSUTCDATETIME()
WHEN NOT MATCHED THEN INSERT (WarehouseId, ProductId, OnHand, Reserved, ReorderLevel, UpdatedAt)
    VALUES (src.WarehouseId, src.ProductId, src.Counted, 0, 10, SYSUTCDATETIME());

-- drop old carts and keep what went
DELETE FROM Sales.Carts
OUTPUT deleted.Id, deleted.CustomerId
WHERE Status = 'abandoned' AND UpdatedAt < DATEADD(DAY, -90, GETDATE());

-- tickets with their first answer time
SELECT t.Id, t.Subject, cat.Name AS Category, DATEDIFF(MINUTE, t.OpenedAt, t.FirstResponseAt) AS Minutes, sla.FirstResponseMinutes
FROM dbo.Tickets t
JOIN dbo.TicketCategories cat ON t.CategoryId = cat.Id
JOIN dbo.SlaPolicies sla ON cat.SlaPolicyId = sla.Id
WHERE t.ClosedAt IS NULL
ORDER BY t.Priority, t.OpenedAt;

-- page two of the products list
SELECT Id, Sku, Name, ListPrice
FROM dbo.Products
WHERE Status = 'active'
ORDER BY Name
OFFSET 50 ROWS FETCH NEXT 50 ROWS ONLY;

-- headcount and pay per department
SELECT d.Name, COUNT(*) AS Headcount, AVG(s.Amount) AS AveragePay
FROM HR.Departments d
JOIN HR.Employees e ON e.DepartmentId = d.Id
JOIN HR.Salaries s ON s.EmployeeId = e.Id AND s.ValidToDate IS NULL
WHERE e.LeftOn IS NULL
GROUP BY d.Name
ORDER BY Headcount DESC;

-- shipments that are late
SELECT s.TrackingNo, o.OrderNo, car.Name AS Carrier, s.ShippedAt
FROM Warehouse.Shipments s
JOIN Sales.Orders o ON s.OrderId = o.Id
JOIN Warehouse.Carriers car ON s.CarrierId = car.Id
JOIN dbo.CustomerAddresses addr ON o.ShippingAddressId = addr.Id
WHERE s.DeliveredAt IS NULL AND s.ShippedAt < DATEADD(DAY, -7, GETDATE()) AND addr.CountryCode = 'NO';

-- running total per customer
SELECT o.CustomerId, o.OrderNo, o.TotalAmount,
       SUM(o.TotalAmount) OVER (PARTITION BY o.CustomerId ORDER BY o.PlacedAt ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS RunningTotal
FROM Sales.Orders o
WHERE o.Status <> 'cancelled';

-- what came in by hand
SELECT b.[Batch No], b.[File Name], b.ImportedAt
FROM dbo.[Import Batches] b
WHERE b.[Row Count] = 0;

-- old system against the new one
SELECT lc.CustName, SUM(lo.Amt) AS OldTotal
FROM dbo.tblLegacyCustomer lc
JOIN dbo.tblLegacyOrder lo ON lo.CustID = lc.CustID
WHERE lo.StatusCd = 'OK'
GROUP BY lc.CustName;

-- stock to reorder
SELECT w.Code, p.Sku, sl.OnHand, sl.Reserved, sup.Name AS SupplierName
FROM Warehouse.StockLevels sl
JOIN Warehouse.Warehouses w ON w.Id = sl.WarehouseId
JOIN dbo.Products p ON p.Id = sl.ProductId
JOIN Warehouse.SupplierProducts sp ON sp.ProductId = p.Id
JOIN Warehouse.Suppliers sup ON sup.Id = sp.SupplierId
WHERE sl.OnHand - sl.Reserved < sl.ReorderLevel;

-- orders by state, one column each
SELECT ChannelId, [open] AS OpenCount, [shipped] AS ShippedCount
FROM (SELECT ChannelId, Status, Id FROM Sales.Orders) src
PIVOT (COUNT(Id) FOR Status IN ([open], [shipped])) pvt;

-- a temp table and its use
SELECT o.CustomerId, MAX(o.PlacedAt) AS LastOrderAt
INTO #recent
FROM Sales.Orders o
GROUP BY o.CustomerId;
SELECT c.Email, r.LastOrderAt
FROM #recent r
JOIN dbo.Customers c ON c.Id = r.CustomerId
WHERE r.LastOrderAt < '2026-06-01';

-- open orders from the view, with their margin
SELECT v.OrderNo, v.CustomerName, v.AgeDays, Sales.fnOrderMargin(v.OrderId) AS Margin
FROM Sales.vOpenOrders v
WHERE v.AgeDays > 14
ORDER BY v.TotalAmount DESC;

-- orders of one customer through the function
SELECT f.OrderNo, f.TotalAmount
FROM Sales.tvfOrdersOfCustomer(1042, '2026-01-01') f
ORDER BY f.PlacedAt;

-- sales by fiscal quarter
SELECT d.FiscalYear, d.FiscalQuarter, SUM(f.Revenue) AS Revenue, SUM(f.Margin) AS Margin
FROM dbo.FactSales f
JOIN dbo.DimDate d ON f.DateKey = d.DateKey
GROUP BY d.FiscalYear, d.FiscalQuarter
ORDER BY d.FiscalYear, d.FiscalQuarter;

-- a new quote
DECLARE @CustomerId BIGINT = 1042;
INSERT INTO Sales.Quotes (QuoteNo, CustomerId, EmployeeId, Status, TotalAmount, ExpiresOn, CreatedAt)
VALUES ('Q-2201', @CustomerId, 17, 'draft', 1250.00, '2026-12-31', SYSUTCDATETIME());

-- spending class of the customers
SELECT c.CustomerNo, seg.Name AS Segment,
       CASE WHEN SUM(i.TotalAmount) > 10000 THEN 'high' WHEN SUM(i.TotalAmount) > 1000 THEN 'middle' ELSE 'low' END AS SpendClass
FROM dbo.Customers c
LEFT JOIN dbo.CustomerSegments seg ON c.SegmentId = seg.Id
JOIN Finance.Invoices i ON i.CustomerId = c.Id
GROUP BY c.CustomerNo, seg.Name;

-- roles of the active users
SELECT u.Username, STRING_AGG(r.Name, ', ') AS Roles
FROM dbo.Users u
JOIN dbo.UserRoles ur ON ur.UserId = u.Id
JOIN dbo.Roles r ON r.Id = ur.RoleId
WHERE u.IsActive = 1
GROUP BY u.Username;

-- ship an order
EXEC Sales.uspShipOrder @OrderId = 5512, @CarrierId = 3, @TrackingNo = 'NO-88123';
