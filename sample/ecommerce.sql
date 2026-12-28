-- A made-up online shop for trying AI Dashboards. SQL Server 2019 or later.
-- Creates the database ShopDemo. It stops if that database already exists, so it never overwrites anything.
-- All dates are relative to the day you run it, so there is always something late.
--
--   sqlcmd -S "(localdb)\MSSQLLocalDB" -E -b -i sample\ecommerce.sql

IF DB_ID(N'ShopDemo') IS NOT NULL
    THROW 50000, 'ShopDemo already exists. Drop it yourself first if you want a fresh copy.', 1;
GO
CREATE DATABASE ShopDemo;
GO
USE ShopDemo;
GO
CREATE TABLE Categories (Id int PRIMARY KEY, Name nvarchar(50) NOT NULL);

CREATE TABLE Customers (
    Id int PRIMARY KEY, FullName nvarchar(100) NOT NULL, Email nvarchar(120) NOT NULL,
    City nvarchar(60) NOT NULL, CreatedDate date NOT NULL, IsTestAccount bit NOT NULL);

CREATE TABLE Products (
    Id int PRIMARY KEY, Sku varchar(20) NOT NULL, Name nvarchar(100) NOT NULL,
    CategoryId int NOT NULL REFERENCES Categories(Id), UnitPrice decimal(10,2) NOT NULL,
    StockQuantity int NOT NULL, ReorderLevel int NOT NULL, IsDiscontinued bit NOT NULL);

-- Status: PENDING (not paid yet), PAID, PACKING, SHIPPED, DELIVERED, CANCELLED
CREATE TABLE Orders (
    Id int PRIMARY KEY, OrderNumber varchar(20) NOT NULL, CustomerId int NOT NULL REFERENCES Customers(Id),
    OrderDate date NOT NULL, Status varchar(12) NOT NULL, CurrencyCode char(3) NOT NULL, OrderTotal decimal(12,2) NOT NULL);

CREATE TABLE OrderItems (
    Id int IDENTITY PRIMARY KEY, OrderId int NOT NULL REFERENCES Orders(Id),
    ProductId int NOT NULL REFERENCES Products(Id), Quantity int NOT NULL, UnitPrice decimal(10,2) NOT NULL);

-- No foreign key to Orders on purpose: the app has to work this link out.
CREATE TABLE Shipments (
    Id int IDENTITY PRIMARY KEY, OrderId int NOT NULL, Carrier nvarchar(40) NOT NULL,
    PromisedDate date NOT NULL, ShippedDate date NULL, DeliveredDate date NULL);

-- Business customers who pay later.
CREATE TABLE InvoiceStatuses (Id int PRIMARY KEY, Name nvarchar(20) NOT NULL);

CREATE TABLE Invoices (
    Id int PRIMARY KEY, InvoiceNumber varchar(20) NOT NULL, CustomerId int NOT NULL REFERENCES Customers(Id),
    InvoiceDate date NOT NULL, DueDate date NOT NULL, InvoiceTotal decimal(12,2) NOT NULL,
    CurrencyCode char(3) NOT NULL, StatusId int NOT NULL REFERENCES InvoiceStatuses(Id), IsDeleted bit NOT NULL);

CREATE TABLE InvoicePayments (
    Id int IDENTITY PRIMARY KEY, InvoiceId int NOT NULL REFERENCES Invoices(Id),
    Amount decimal(12,2) NOT NULL, PaidDate date NOT NULL, IsVoided bit NOT NULL);
GO
SET NOCOUNT ON;
DECLARE @today date = CAST(GETDATE() AS date);

INSERT Categories VALUES (1, N'Kitchen'), (2, N'Home office'), (3, N'Garden'), (4, N'Lighting'), (5, N'Bath');
INSERT InvoiceStatuses VALUES (1, N'Draft'), (2, N'Sent'), (3, N'Part paid'), (4, N'Paid'), (5, N'Cancelled');

SELECT TOP (3000) n = CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int)
INTO #n FROM sys.all_objects a CROSS JOIN sys.all_objects b;

INSERT Customers
SELECT n,
    CONCAT(CHOOSE(n % 12 + 1, N'Ava', N'Noah', N'Maya', N'Omar', N'Lena', N'Sam', N'Iris', N'Yusuf', N'Nora', N'Leo', N'Zara', N'Hugo'), N' ',
           CHOOSE(n % 17 + 1, N'Khan', N'Silva', N'Meyer', N'Okafor', N'Rossi', N'Novak', N'Patel', N'Larsen', N'Costa', N'Haddad', N'Kim', N'Walsh', N'Dubois', N'Moreno', N'Berg', N'Sato', N'Price')),
    CONCAT('customer', n, '@example.com'),
    CHOOSE(n % 8 + 1, N'London', N'Leeds', N'Bristol', N'Glasgow', N'Cardiff', N'Dublin', N'Paris', N'Berlin'),
    DATEADD(day, -(n * 37 % 700) - 1, @today),
    CASE WHEN n IN (199, 200) THEN 1 ELSE 0 END
FROM #n WHERE n <= 200;

-- Products 4, 11, 19, 27 and 36 are below their reorder level.
INSERT Products
SELECT n, CONCAT('SKU-', 1000 + n),
    CONCAT(CHOOSE(n % 8 + 1, N'Oak', N'Steel', N'Linen', N'Ceramic', N'Bamboo', N'Brass', N'Glass', N'Cotton'), N' ',
           CHOOSE((n - 1) % 5 + 1, N'kettle', N'desk tray', N'planter', N'table lamp', N'towel set'), N' ', n),
    (n - 1) % 5 + 1,
    (n * 13 % 80) + 5.50,
    CASE WHEN n IN (4, 11, 19, 27, 36) THEN n % 6 WHEN n IN (58, 59) THEN 0 ELSE 40 + n * 7 % 90 END,
    10 + n % 15,
    CASE WHEN n IN (58, 59) THEN 1 ELSE 0 END
FROM #n WHERE n <= 60;

-- 1,500 orders over the last year. The newest are still in progress.
INSERT Orders
SELECT n, CONCAT('WEB-', 10000 + n), (n * 73 % 200) + 1, DATEADD(day, -age, @today),
    CASE
        WHEN n % 29 = 0 THEN 'CANCELLED'
        WHEN age <= 3 THEN CHOOSE(n % 3 + 1, 'PENDING', 'PAID', 'PACKING')
        WHEN age <= 20 AND n % 11 = 0 THEN 'PACKING'
        WHEN age <= 8 THEN 'SHIPPED'
        ELSE 'DELIVERED'
    END,
    'GBP', 0
FROM (SELECT n, age = (1500 - n) * 365 / 1500 FROM #n WHERE n <= 1500) o;

INSERT OrderItems (OrderId, ProductId, Quantity, UnitPrice)
SELECT o.Id, p.Id, (o.Id + line.n) % 3 + 1, p.UnitPrice
FROM Orders o
JOIN #n line ON line.n <= o.Id % 3 + 1
JOIN Products p ON p.Id = (o.Id * 7 + line.n * 11) % 57 + 1;

UPDATE o SET OrderTotal = i.Total
FROM Orders o JOIN (SELECT OrderId, Total = SUM(Quantity * UnitPrice) FROM OrderItems GROUP BY OrderId) i ON i.OrderId = o.Id;

INSERT Shipments (OrderId, Carrier, PromisedDate, ShippedDate, DeliveredDate)
SELECT Id, CHOOSE(Id % 3 + 1, N'Royal Mail', N'DPD', N'Evri'), DATEADD(day, 5, OrderDate),
    CASE WHEN Status IN ('SHIPPED', 'DELIVERED') THEN CASE WHEN DATEADD(day, 2, OrderDate) > @today THEN @today ELSE DATEADD(day, 2, OrderDate) END END,
    CASE WHEN Status = 'DELIVERED' THEN DATEADD(day, 4, OrderDate) END
FROM Orders WHERE Status IN ('PAID', 'PACKING', 'SHIPPED', 'DELIVERED');

-- 120 invoices, one every three days. Every ninth one older than 30 days is still unpaid.
INSERT Invoices
SELECT n, CONCAT('INV-', 2000 + n), (n * 31 % 40) + 1, DATEADD(day, -age, @today), DATEADD(day, 30 - age, @today),
    250 + n * 137 % 2400, CASE WHEN (n * 31 % 40) % 7 = 0 THEN 'EUR' ELSE 'GBP' END,
    CASE WHEN age <= 30 THEN 2 WHEN n % 9 = 0 THEN 2 ELSE 4 END, 0
FROM (SELECT n, age = (121 - n) * 3 FROM #n WHERE n <= 120) i;

INSERT InvoicePayments (InvoiceId, Amount, PaidDate, IsVoided)
SELECT Id, InvoiceTotal, DATEADD(day, 20, InvoiceDate), 0 FROM Invoices WHERE StatusId = 4;

-- Awkward cases a dashboard must get right.
INSERT Invoices VALUES
    (121, 'INV-2121', 5, DATEADD(day, -75, @today), DATEADD(day, -45, @today), 1000, 'GBP', 3, 0),  -- part paid twice: 500 left
    (122, 'INV-2122', 6, DATEADD(day, -90, @today), DATEADD(day, -60, @today), 640, 'GBP', 2, 0),   -- payment voided: 640 left
    (123, 'INV-2123', 7, DATEADD(day, -90, @today), DATEADD(day, -60, @today), 5000, 'GBP', 5, 0),  -- cancelled
    (124, 'INV-2124', 8, DATEADD(day, -90, @today), DATEADD(day, -60, @today), 7000, 'GBP', 1, 0),  -- draft
    (125, 'INV-2125', 9, DATEADD(day, -90, @today), DATEADD(day, -60, @today), 9000, 'GBP', 2, 1);  -- deleted

INSERT InvoicePayments (InvoiceId, Amount, PaidDate, IsVoided) VALUES
    (121, 300, DATEADD(day, -50, @today), 0),
    (121, 200, DATEADD(day, -40, @today), 0),
    (122, 640, DATEADD(day, -30, @today), 1);
GO
-- What a correct dashboard should show today. Compare your cards with these.
SET NOCOUNT ON;
DECLARE @today date = CAST(GETDATE() AS date);

SELECT [Card] = 'Overdue invoices', Currency = i.CurrencyCode, Items = COUNT(*), Amount = SUM(i.InvoiceTotal - ISNULL(p.Paid, 0))
FROM Invoices i
OUTER APPLY (SELECT Paid = SUM(Amount) FROM InvoicePayments WHERE InvoiceId = i.Id AND IsVoided = 0) p
WHERE i.IsDeleted = 0 AND i.StatusId IN (2, 3) AND i.DueDate < @today
GROUP BY i.CurrencyCode;

SELECT [Card] = 'Orders waiting to be shipped (PAID or PACKING)', Items = COUNT(*) FROM Orders WHERE Status IN ('PAID', 'PACKING');

SELECT [Card] = 'Late shipments', Items = COUNT(*)
FROM Shipments WHERE ShippedDate IS NULL AND PromisedDate < @today;

SELECT [Card] = 'Low stock', Items = COUNT(*) FROM Products WHERE StockQuantity < ReorderLevel AND IsDiscontinued = 0;
GO
