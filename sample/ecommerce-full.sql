-- A complete made-up e-commerce business for testing AI Dashboards. SQL Server 2019 or later.
-- Creates the database ShopComplete. It stops if that database already exists, so it never overwrites anything.
-- Every table has at least 1,000 rows. Dates are relative to the day you run it, over the last two years.
--
--   sqlcmd -S "(localdb)\MSSQLLocalDB" -E -b -I -i sample\ecommerce-full.sql

IF DB_ID(N'ShopComplete') IS NOT NULL
    THROW 50000, 'ShopComplete already exists. Drop it yourself first if you want a fresh copy.', 1;
GO
CREATE DATABASE ShopComplete;
GO
ALTER DATABASE ShopComplete SET RECOVERY SIMPLE;
GO
USE ShopComplete;
GO
---------------------------------------------------------------- people and catalogue
CREATE TABLE Employees (
    Id int PRIMARY KEY, FullName nvarchar(100) NOT NULL, Department nvarchar(40) NOT NULL,
    JobTitle nvarchar(60) NOT NULL, HireDate date NOT NULL, IsActive bit NOT NULL);
CREATE TABLE Customers (
    Id int PRIMARY KEY, FullName nvarchar(100) NOT NULL, Email nvarchar(120) NOT NULL,
    CustomerType varchar(10) NOT NULL,            -- RETAIL, BUSINESS (business customers pay on account)
    CountryCode char(2) NOT NULL, CreatedDate date NOT NULL, IsTestAccount bit NOT NULL, IsDeleted bit NOT NULL);
CREATE TABLE CustomerAddresses (
    Id int PRIMARY KEY, CustomerId int NOT NULL REFERENCES Customers(Id), AddressType varchar(10) NOT NULL,
    Street nvarchar(120) NOT NULL, City nvarchar(60) NOT NULL, PostCode varchar(12) NOT NULL, CountryCode char(2) NOT NULL);
CREATE TABLE Categories (
    Id int PRIMARY KEY, Name nvarchar(80) NOT NULL, ParentCategoryId int NULL REFERENCES Categories(Id));
CREATE TABLE Suppliers (
    Id int PRIMARY KEY, Name nvarchar(100) NOT NULL, ContactEmail nvarchar(120) NOT NULL, CountryCode char(2) NOT NULL,
    PaymentTermsDays int NOT NULL, LeadTimeDays int NOT NULL, IsActive bit NOT NULL);
CREATE TABLE Products (
    Id int PRIMARY KEY, Sku varchar(20) NOT NULL, Name nvarchar(120) NOT NULL,
    CategoryId int NOT NULL REFERENCES Categories(Id), UnitPrice decimal(10,2) NOT NULL, UnitCost decimal(10,2) NOT NULL,
    CreatedDate date NOT NULL, IsDiscontinued bit NOT NULL);
CREATE TABLE SupplierProducts (
    Id int PRIMARY KEY, SupplierId int NOT NULL REFERENCES Suppliers(Id), ProductId int NOT NULL REFERENCES Products(Id),
    SupplierSku varchar(20) NOT NULL, CostPrice decimal(10,2) NOT NULL, IsPreferred bit NOT NULL);
---------------------------------------------------------------- stock
CREATE TABLE Warehouses (
    Id int PRIMARY KEY, Name nvarchar(80) NOT NULL, WarehouseType varchar(12) NOT NULL,  -- CENTRAL, REGIONAL, PICKUP_POINT
    City nvarchar(60) NOT NULL, IsActive bit NOT NULL);
CREATE TABLE Inventory (
    Id int PRIMARY KEY, ProductId int NOT NULL REFERENCES Products(Id), WarehouseId int NOT NULL REFERENCES Warehouses(Id),
    QuantityOnHand int NOT NULL, ReservedQuantity int NOT NULL, ReorderLevel int NOT NULL, LastCountDate date NOT NULL);
---------------------------------------------------------------- selling
CREATE TABLE Coupons (
    Id int PRIMARY KEY, Code varchar(20) NOT NULL, DiscountPercent int NOT NULL,
    ValidFrom date NOT NULL, ValidTo date NOT NULL, IsActive bit NOT NULL);
CREATE TABLE Carts (
    Id int PRIMARY KEY, CustomerId int NOT NULL REFERENCES Customers(Id), CreatedDate date NOT NULL,
    CartStatus varchar(12) NOT NULL);             -- ACTIVE, ABANDONED, CONVERTED
CREATE TABLE CartItems (
    Id int PRIMARY KEY, CartId int NOT NULL REFERENCES Carts(Id), ProductId int NOT NULL REFERENCES Products(Id),
    Quantity int NOT NULL, UnitPrice decimal(10,2) NOT NULL);
CREATE TABLE Orders (
    Id int PRIMARY KEY, OrderNumber varchar(20) NOT NULL, CustomerId int NOT NULL REFERENCES Customers(Id),
    ShippingAddressId int NOT NULL REFERENCES CustomerAddresses(Id), CouponId int NULL REFERENCES Coupons(Id),
    OrderDate date NOT NULL,
    OrderStatus varchar(12) NOT NULL,             -- PENDING, PAID, PACKING, SHIPPED, DELIVERED, CANCELLED
    SalesChannel varchar(12) NOT NULL, CurrencyCode char(3) NOT NULL,
    Subtotal decimal(12,2) NOT NULL, DiscountAmount decimal(12,2) NOT NULL, TaxAmount decimal(12,2) NOT NULL,
    ShippingFee decimal(12,2) NOT NULL, OrderTotal decimal(12,2) NOT NULL);
CREATE TABLE OrderItems (
    Id int PRIMARY KEY, OrderId int NOT NULL REFERENCES Orders(Id), ProductId int NOT NULL REFERENCES Products(Id),
    Quantity int NOT NULL, UnitPrice decimal(10,2) NOT NULL, LineTotal decimal(12,2) NOT NULL);
---------------------------------------------------------------- money in
CREATE TABLE Invoices (
    Id int PRIMARY KEY, InvoiceNumber varchar(20) NOT NULL, OrderId int NOT NULL REFERENCES Orders(Id),
    CustomerId int NOT NULL REFERENCES Customers(Id), InvoiceDate date NOT NULL, DueDate date NOT NULL,
    InvoiceStatus varchar(10) NOT NULL,           -- DRAFT, SENT, PART_PAID, PAID, CANCELLED, VOID
    CurrencyCode char(3) NOT NULL, InvoiceTotal decimal(12,2) NOT NULL, IsDeleted bit NOT NULL);
CREATE TABLE Payments (
    Id int IDENTITY PRIMARY KEY, InvoiceId int NOT NULL REFERENCES Invoices(Id), PaymentDate date NOT NULL,
    PaymentMethod varchar(12) NOT NULL,
    PaymentStatus varchar(12) NOT NULL,           -- SUCCEEDED, FAILED, VOIDED, PENDING, CHARGEBACK
    CurrencyCode char(3) NOT NULL, Amount decimal(12,2) NOT NULL);
---------------------------------------------------------------- delivery and returns
CREATE TABLE Carriers (
    Id int PRIMARY KEY, Name nvarchar(80) NOT NULL, ServiceLevel varchar(10) NOT NULL, CountryCode char(2) NOT NULL);
CREATE TABLE Shipments (
    Id int IDENTITY PRIMARY KEY, OrderId int NOT NULL REFERENCES Orders(Id), CarrierId int NOT NULL REFERENCES Carriers(Id),
    WarehouseId int NOT NULL REFERENCES Warehouses(Id), TrackingNumber varchar(30) NOT NULL,
    ShipmentStatus varchar(10) NOT NULL,          -- PENDING, SHIPPED, DELIVERED, LOST
    PromisedDate date NOT NULL, ShippedDate date NULL, DeliveredDate date NULL);
CREATE TABLE ShipmentItems (
    Id int IDENTITY PRIMARY KEY, ShipmentId int NOT NULL REFERENCES Shipments(Id),
    OrderItemId int NOT NULL REFERENCES OrderItems(Id), Quantity int NOT NULL);
CREATE TABLE Returns (
    Id int PRIMARY KEY, OrderId int NOT NULL REFERENCES Orders(Id), RequestDate date NOT NULL,
    ReturnStatus varchar(10) NOT NULL,            -- REQUESTED, APPROVED, RECEIVED, REFUNDED, REJECTED
    ReturnReason nvarchar(40) NOT NULL);
CREATE TABLE ReturnItems (
    Id int IDENTITY PRIMARY KEY, ReturnId int NOT NULL REFERENCES Returns(Id),
    OrderItemId int NOT NULL REFERENCES OrderItems(Id), Quantity int NOT NULL, RefundAmount decimal(12,2) NOT NULL);
CREATE TABLE Refunds (
    Id int IDENTITY PRIMARY KEY, PaymentId int NOT NULL REFERENCES Payments(Id), ReturnId int NULL REFERENCES Returns(Id),
    RefundDate date NOT NULL, RefundStatus varchar(10) NOT NULL, CurrencyCode char(3) NOT NULL, Amount decimal(12,2) NOT NULL);
---------------------------------------------------------------- buying
CREATE TABLE PurchaseOrders (
    Id int PRIMARY KEY, PoNumber varchar(20) NOT NULL, SupplierId int NOT NULL REFERENCES Suppliers(Id),
    WarehouseId int NOT NULL REFERENCES Warehouses(Id), OrderDate date NOT NULL, ExpectedDate date NOT NULL,
    ReceivedDate date NULL,
    PoStatus varchar(20) NOT NULL,                -- DRAFT, SENT, PARTIALLY_RECEIVED, RECEIVED, CANCELLED
    CurrencyCode char(3) NOT NULL, PoTotal decimal(12,2) NOT NULL);
CREATE TABLE PurchaseOrderItems (
    Id int PRIMARY KEY, PurchaseOrderId int NOT NULL REFERENCES PurchaseOrders(Id),
    ProductId int NOT NULL REFERENCES Products(Id), QuantityOrdered int NOT NULL, QuantityReceived int NOT NULL,
    UnitCost decimal(10,2) NOT NULL);
CREATE TABLE SupplierInvoices (
    Id int PRIMARY KEY, InvoiceNumber varchar(20) NOT NULL, PurchaseOrderId int NOT NULL REFERENCES PurchaseOrders(Id),
    SupplierId int NOT NULL REFERENCES Suppliers(Id), InvoiceDate date NOT NULL, DueDate date NOT NULL,
    InvoiceStatus varchar(10) NOT NULL,           -- UNPAID, PART_PAID, PAID, DISPUTED
    CurrencyCode char(3) NOT NULL, InvoiceTotal decimal(12,2) NOT NULL);
CREATE TABLE SupplierPayments (
    Id int IDENTITY PRIMARY KEY, SupplierInvoiceId int NOT NULL REFERENCES SupplierInvoices(Id),
    PaymentDate date NOT NULL, Amount decimal(12,2) NOT NULL);
CREATE TABLE StockMovements (
    Id int IDENTITY PRIMARY KEY, ProductId int NOT NULL REFERENCES Products(Id),
    WarehouseId int NOT NULL REFERENCES Warehouses(Id), MovementDate date NOT NULL,
    MovementType varchar(12) NOT NULL,            -- PURCHASE, SALE, RETURN, ADJUSTMENT
    Quantity int NOT NULL);
---------------------------------------------------------------- subscriptions
CREATE TABLE SubscriptionPlans (
    Id int PRIMARY KEY, Name nvarchar(140) NOT NULL, ProductId int NOT NULL REFERENCES Products(Id),
    BillingCycle varchar(10) NOT NULL, Price decimal(10,2) NOT NULL, IsActive bit NOT NULL);
CREATE TABLE Subscriptions (
    Id int PRIMARY KEY, CustomerId int NOT NULL REFERENCES Customers(Id),
    PlanId int NOT NULL REFERENCES SubscriptionPlans(Id), StartDate date NOT NULL, NextBillingDate date NULL,
    CancelledDate date NULL,
    SubscriptionStatus varchar(10) NOT NULL);     -- TRIAL, ACTIVE, PAUSED, PAST_DUE, CANCELLED
CREATE TABLE SubscriptionCharges (
    Id int IDENTITY PRIMARY KEY, SubscriptionId int NOT NULL REFERENCES Subscriptions(Id), ChargeDate date NOT NULL,
    ChargeStatus varchar(10) NOT NULL,            -- PAID, FAILED, PENDING
    CurrencyCode char(3) NOT NULL, Amount decimal(10,2) NOT NULL);
---------------------------------------------------------------- finance
CREATE TABLE LedgerAccounts (
    Id int PRIMARY KEY, AccountCode varchar(12) NOT NULL, Name nvarchar(100) NOT NULL,
    AccountType varchar(10) NOT NULL, ParentAccountId int NULL REFERENCES LedgerAccounts(Id));
CREATE TABLE JournalEntries (
    Id int PRIMARY KEY, EntryDate date NOT NULL, Description nvarchar(120) NOT NULL,
    InvoiceId int NULL REFERENCES Invoices(Id), PaymentId int NULL REFERENCES Payments(Id));
CREATE TABLE JournalLines (
    Id int IDENTITY PRIMARY KEY, JournalEntryId int NOT NULL REFERENCES JournalEntries(Id),
    LedgerAccountId int NOT NULL REFERENCES LedgerAccounts(Id), CurrencyCode char(3) NOT NULL,
    Debit decimal(12,2) NOT NULL, Credit decimal(12,2) NOT NULL);
CREATE TABLE Expenses (
    Id int PRIMARY KEY, LedgerAccountId int NOT NULL REFERENCES LedgerAccounts(Id),
    EmployeeId int NOT NULL REFERENCES Employees(Id), ExpenseDate date NOT NULL, Description nvarchar(120) NOT NULL,
    ExpenseStatus varchar(10) NOT NULL,           -- SUBMITTED, APPROVED, PAID, REJECTED
    CurrencyCode char(3) NOT NULL, Amount decimal(12,2) NOT NULL);
---------------------------------------------------------------- service
CREATE TABLE ProductReviews (
    Id int PRIMARY KEY, ProductId int NOT NULL REFERENCES Products(Id), CustomerId int NOT NULL REFERENCES Customers(Id),
    ReviewDate date NOT NULL, Rating int NOT NULL, IsApproved bit NOT NULL);
CREATE TABLE SupportTickets (
    Id int PRIMARY KEY, CustomerId int NOT NULL REFERENCES Customers(Id), OrderId int NULL REFERENCES Orders(Id),
    AssignedEmployeeId int NULL REFERENCES Employees(Id), OpenedDate date NOT NULL, DueDate date NOT NULL,
    ClosedDate date NULL, TicketPriority varchar(8) NOT NULL,
    TicketStatus varchar(10) NOT NULL);           -- OPEN, PENDING, RESOLVED, CLOSED
GO
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @today date = CAST(GETDATE() AS date);

-- Numbers with a few fixed pseudo-random values each, so every run makes the same business.
SELECT n,
    a = CONVERT(int, SUBSTRING(h, 1, 3)), b = CONVERT(int, SUBSTRING(h, 4, 3)),
    c = CONVERT(int, SUBSTRING(h, 7, 3)), d = CONVERT(int, SUBSTRING(h, 10, 3)), e = CONVERT(int, SUBSTRING(h, 13, 3))
INTO #n
FROM (SELECT n, h = HASHBYTES('MD5', CAST(n AS varchar(10)))
      FROM (SELECT TOP (60000) n = CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int)
            FROM sys.all_objects x CROSS JOIN sys.all_objects y) q) r;
CREATE UNIQUE CLUSTERED INDEX ix ON #n (n);

INSERT Employees
SELECT n, CONCAT(CHOOSE(a % 10 + 1, N'Amy', N'Ben', N'Carla', N'Dev', N'Elena', N'Farid', N'Grace', N'Hasan', N'Ines', N'Jon'), N' ',
                 CHOOSE(b % 10 + 1, N'Ali', N'Brown', N'Chen', N'Diaz', N'Evans', N'Fischer', N'Gupta', N'Haque', N'Ivanov', N'Jones')),
    CHOOSE(c % 6 + 1, N'Sales', N'Warehouse', N'Support', N'Finance', N'Buying', N'Marketing'),
    CHOOSE(d % 4 + 1, N'Associate', N'Specialist', N'Team lead', N'Manager'),
    DATEADD(day, -(e % 1800), @today), IIF(a % 12 = 0, 0, 1)
FROM #n WHERE n <= 1000;

INSERT Customers
SELECT n,
    CONCAT(CHOOSE(a % 12 + 1, N'Ava', N'Noah', N'Maya', N'Omar', N'Lena', N'Sam', N'Iris', N'Yusuf', N'Nora', N'Leo', N'Zara', N'Hugo'), N' ',
           CHOOSE(b % 15 + 1, N'Khan', N'Silva', N'Meyer', N'Okafor', N'Rossi', N'Novak', N'Patel', N'Larsen', N'Costa', N'Haddad', N'Kim', N'Walsh', N'Dubois', N'Moreno', N'Berg')),
    CONCAT('customer', n, '@example.com'), IIF(c % 100 < 18, 'BUSINESS', 'RETAIL'),
    CHOOSE(d % 6 + 1, 'GB', 'GB', 'GB', 'US', 'DE', 'FR'),
    DATEADD(day, -(e % 1000) - 730 * IIF(n <= 1500, 1, 0), @today), IIF(n % 500 = 0, 1, 0), IIF(n % 333 = 0, 1, 0)
FROM #n WHERE n <= 3000;

-- Every customer has a shipping address with the same number; a third also have a billing address.
INSERT CustomerAddresses
SELECT x.n, c.Id, IIF(x.n <= 3000, 'SHIPPING', 'BILLING'), CONCAT(x.a % 200 + 1, N' ', CHOOSE(x.b % 5 + 1, N'High Street', N'Park Road', N'Mill Lane', N'Station Road', N'Church Street')),
    CHOOSE(x.c % 8 + 1, N'London', N'Leeds', N'Bristol', N'Glasgow', N'New York', N'Berlin', N'Paris', N'Austin'),
    CONCAT(CHAR(65 + x.d % 26), CHAR(65 + x.e % 26), x.a % 90 + 10, ' ', x.b % 9 + 1, 'AB'), c.CountryCode
FROM #n x JOIN Customers c ON c.Id = IIF(x.n <= 3000, x.n, (x.n - 3000) * 3)
WHERE x.n <= 4000;

INSERT Categories
SELECT n, CHOOSE(n, N'Kitchen', N'Home office', N'Garden', N'Lighting', N'Bath', N'Bedroom', N'Living room', N'Outdoor', N'Kids', N'Pet', N'Fitness', N'Electronics'), NULL
FROM #n WHERE n <= 12;
INSERT Categories
SELECT n, CONCAT(p.Name, N' / ', CHOOSE(a % 8 + 1, N'Storage', N'Decor', N'Tools', N'Textiles', N'Accessories', N'Furniture', N'Appliances', N'Gifts'), N' ', n), p.Id
FROM #n JOIN Categories p ON p.Id = (n % 12) + 1
WHERE n BETWEEN 13 AND 1000;

INSERT Suppliers
SELECT n, CONCAT(CHOOSE(a % 8 + 1, N'Northwind', N'Bluepeak', N'Summit', N'Harbour', N'Cedar', N'Ironbridge', N'Willow', N'Copperfield'), N' ',
                 CHOOSE(b % 4 + 1, N'Trading', N'Supplies', N'Wholesale', N'Manufacturing'), N' ', n),
    CONCAT('sales@supplier', n, '.example.com'), CHOOSE(c % 5 + 1, 'GB', 'CN', 'DE', 'US', 'IN'),
    CHOOSE(d % 3 + 1, 14, 30, 60), e % 28 + 3, IIF(a % 25 = 0, 0, 1)
FROM #n WHERE n <= 1000;

INSERT Products
SELECT n, CONCAT('SKU-', 10000 + n),
    CONCAT(CHOOSE(a % 8 + 1, N'Oak', N'Steel', N'Linen', N'Ceramic', N'Bamboo', N'Brass', N'Glass', N'Cotton'), N' ',
           CHOOSE(b % 10 + 1, N'kettle', N'desk tray', N'planter', N'table lamp', N'towel set', N'shelf', N'mug', N'cushion', N'rug', N'clock'), N' ', n),
    (c % 1000) + 1, price, CAST(price * (0.4 + (d % 25) / 100.0) AS decimal(10,2)),
    DATEADD(day, -(e % 900) - 60, @today), IIF(a % 30 = 0, 1, 0)
FROM (SELECT n, a, b, c, d, e, price = CAST(d % 120 + 4 + 0.99 AS decimal(10,2)) FROM #n WHERE n <= 1500) x;

INSERT SupplierProducts
SELECT x.n, IIF(x.n <= 1500, p.Id % 1000 + 1, x.a % 1000 + 1), p.Id, CONCAT('S-', x.n),
    CAST(p.UnitCost * (1 + (x.b % 10) / 100.0) AS decimal(10,2)), IIF(x.n <= 1500, 1, 0)
FROM #n x JOIN Products p ON p.Id = (x.n - 1) % 1500 + 1
WHERE x.n <= 2200;

INSERT Warehouses
SELECT n, CONCAT(CHOOSE(a % 8 + 1, N'London', N'Leeds', N'Bristol', N'Glasgow', N'New York', N'Berlin', N'Paris', N'Austin'),
                 IIF(n <= 3, N' central warehouse ', IIF(n <= 20, N' regional warehouse ', N' pickup point ')), n),
    IIF(n <= 3, 'CENTRAL', IIF(n <= 20, 'REGIONAL', 'PICKUP_POINT')),
    CHOOSE(a % 8 + 1, N'London', N'Leeds', N'Bristol', N'Glasgow', N'New York', N'Berlin', N'Paris', N'Austin'),
    IIF(n > 20 AND b % 20 = 0, 0, 1)
FROM #n WHERE n <= 1000;

-- Three warehouses for each product. Some are low, some empty and some overstocked.
INSERT Inventory
SELECT x.n, (x.n - 1) / 3 + 1, (x.n - 1) % 3 + 1 + IIF(x.b % 4 = 0, 3, 0),
    CASE WHEN x.a % 100 < 3 THEN 0 WHEN x.a % 100 < 11 THEN x.c % 10 WHEN x.a % 100 > 96 THEN 900 + x.c % 500 ELSE 30 + x.c % 200 END,
    CASE WHEN x.a % 100 < 3 THEN 0 ELSE x.d % 6 END, 10 + x.e % 20, DATEADD(day, -(x.b % 90), @today)
FROM #n x WHERE x.n <= 4500;

INSERT Coupons
SELECT n, CONCAT('SAVE', n), CHOOSE(a % 4 + 1, 5, 10, 15, 20), start, DATEADD(day, 30 + b % 90, start), IIF(DATEADD(day, 30 + b % 90, start) >= @today, 1, 0)
FROM (SELECT n, a, b, start = DATEADD(day, -730 + (n * 750 / 1000), @today) FROM #n WHERE n <= 1000) x;

INSERT Carts
SELECT n, a % 3000 + 1, DATEADD(day, -(b % 120), @today),
    CASE WHEN b % 120 <= 2 THEN 'ACTIVE' WHEN c % 3 = 0 THEN 'CONVERTED' ELSE 'ABANDONED' END
FROM #n WHERE n <= 2000;
INSERT CartItems
SELECT x.n, (x.n - 1) % 2000 + 1, p.Id, x.a % 3 + 1, p.UnitPrice
FROM #n x JOIN Products p ON p.Id = x.b % 1500 + 1
WHERE x.n <= 4500;

---------------------------------------------------------------- orders
-- 12,000 orders over two years, with more of them recently.
SELECT Id = n, CustomerId = a % 3000 + 1, a, b, c, d, e,
    Age = CAST(730 * (1 - POWER(n / 12000.0, 0.75)) AS int),
    Status = CAST('' AS varchar(12))
INTO #o FROM #n WHERE n <= 12000;

UPDATE #o SET Status = CASE
    WHEN b % 100 < 5 THEN 'CANCELLED'
    WHEN Age <= 2 THEN CHOOSE(c % 3 + 1, 'PENDING', 'PAID', 'PACKING')
    WHEN Age <= 8 THEN CHOOSE(c % 5 + 1, 'PAID', 'PACKING', 'SHIPPED', 'SHIPPED', 'SHIPPED')
    WHEN c % 200 = 0 THEN 'PACKING'        -- stuck and late
    WHEN c % 200 = 1 THEN 'PENDING'        -- never paid
    WHEN c % 100 = 2 THEN 'SHIPPED'        -- on the way for too long
    ELSE 'DELIVERED' END;

-- Worked out in two steps so that each join has a plain key; in one step SQL Server picks a very slow plan.
SELECT OrderId = o.Id, LineNumber = l.n, Seed = o.Id * 4 - l.n + 1
INTO #l
FROM #o o JOIN (VALUES (1), (2), (3), (4)) l(n) ON l.n <= o.d % 4 + 1;

SELECT l.OrderId, l.LineNumber, Quantity = x.a % 4 + 1,
    ProductId = IIF(x.b % 5 = 0, x.c % 40, x.c % 1500) + 1       -- forty best sellers
INTO #k
FROM #l l JOIN #n x ON x.n = l.Seed;

SELECT Id = CAST(ROW_NUMBER() OVER (ORDER BY k.OrderId, k.LineNumber) AS int), k.OrderId, k.ProductId, k.Quantity, p.UnitPrice
INTO #i
FROM #k k JOIN Products p ON p.Id = k.ProductId;
CREATE CLUSTERED INDEX ix ON #i (OrderId);

INSERT Orders
SELECT o.Id, CONCAT('WEB-', 100000 + o.Id), o.CustomerId, o.CustomerId, cp.Id, DATEADD(day, -o.Age, @today), o.Status,
    CHOOSE(o.e % 5 + 1, 'WEB', 'WEB', 'MOBILE', 'MARKETPLACE', 'PHONE'),
    CASE c.CountryCode WHEN 'GB' THEN 'GBP' WHEN 'US' THEN 'USD' ELSE 'EUR' END,
    s.Subtotal, m.Discount, m.Tax, m.Fee, s.Subtotal - m.Discount + m.Tax + m.Fee
FROM #o o
JOIN Customers c ON c.Id = o.CustomerId
JOIN (SELECT OrderId, Subtotal = CAST(SUM(Quantity * UnitPrice) AS decimal(12,2)) FROM #i GROUP BY OrderId) s ON s.OrderId = o.Id
LEFT JOIN Coupons cp ON o.a % 7 = 0 AND cp.Id = 1000 * (730 - o.Age) / 750 + 1
CROSS APPLY (SELECT Discount = CAST(s.Subtotal * ISNULL(cp.DiscountPercent, 0) / 100.0 AS decimal(12,2))) d
CROSS APPLY (SELECT Discount = d.Discount, Tax = CAST((s.Subtotal - d.Discount) * 0.20 AS decimal(12,2)),
    Fee = CAST(IIF(s.Subtotal > 100, 0, 4.99) AS decimal(12,2))) m;

INSERT OrderItems SELECT Id, OrderId, ProductId, Quantity, UnitPrice, Quantity * UnitPrice FROM #i;
CREATE INDEX IX_OrderItems_OrderId ON OrderItems (OrderId);
CREATE INDEX IX_Orders_CustomerId ON Orders (CustomerId);

---------------------------------------------------------------- invoices and payments
-- Shoppers pay at once. Business customers pay within 30 days, and not all of them do.
INSERT Invoices
SELECT CAST(ROW_NUMBER() OVER (ORDER BY o.Id) AS int), CONCAT('INV-', 100000 + o.Id), o.Id, o.CustomerId,
    o.OrderDate, DATEADD(day, IIF(c.CustomerType = 'BUSINESS', 30, 0), o.OrderDate),
    CASE
        WHEN o.OrderStatus = 'CANCELLED' THEN IIF(x.b % 2 = 0, 'CANCELLED', 'VOID')
        WHEN c.CustomerType = 'RETAIL' THEN IIF(x.a % 250 = 0, 'SENT', 'PAID')        -- chargebacks
        WHEN x.a % 4 = 0 AND DATEDIFF(day, o.OrderDate, @today) <= 10 THEN 'DRAFT'
        WHEN DATEDIFF(day, o.OrderDate, @today) <= 30 THEN CHOOSE(x.c % 4 + 1, 'SENT', 'SENT', 'PAID', 'PART_PAID')
        WHEN x.c % 100 < 9 THEN 'SENT'
        WHEN x.c % 100 < 16 THEN 'PART_PAID'
        ELSE 'PAID' END,
    o.CurrencyCode, o.OrderTotal, IIF(o.Id % 1500 = 0, 1, 0)
FROM Orders o
JOIN Customers c ON c.Id = o.CustomerId
JOIN #o x ON x.Id = o.Id
WHERE o.OrderStatus <> 'PENDING';

-- Failed attempts, then the money that arrived.
INSERT Payments
SELECT i.Id, i.InvoiceDate, 'CARD', 'FAILED', i.CurrencyCode, i.InvoiceTotal FROM Invoices i WHERE i.Id % 17 = 0;

INSERT Payments
SELECT i.Id, paid.OnDate, CHOOSE(i.Id % 3 + 1, 'CARD', 'PAYPAL', 'BANK'), 'SUCCEEDED', i.CurrencyCode,
    IIF(part.n = 1, CAST(i.InvoiceTotal * IIF(two.Halves = 2, 0.5, 1) AS decimal(12,2)), i.InvoiceTotal - CAST(i.InvoiceTotal * 0.5 AS decimal(12,2)))
FROM Invoices i
JOIN Customers c ON c.Id = i.CustomerId
CROSS APPLY (SELECT Halves = IIF(c.CustomerType = 'BUSINESS' AND i.Id % 6 = 0, 2, 1)) two
JOIN (VALUES (1), (2)) part(n) ON part.n <= two.Halves
CROSS APPLY (SELECT Raw = DATEADD(day, IIF(c.CustomerType = 'BUSINESS', 8 + (i.Id % 30) + (part.n - 1) * 7, 0), i.InvoiceDate)) r
CROSS APPLY (SELECT OnDate = IIF(r.Raw > @today, @today, r.Raw)) paid
WHERE i.InvoiceStatus = 'PAID'
ORDER BY i.Id, part.n;

INSERT Payments
SELECT i.Id, IIF(DATEADD(day, 14, i.InvoiceDate) > @today, @today, DATEADD(day, 14, i.InvoiceDate)), 'BANK', 'SUCCEEDED',
    i.CurrencyCode, CAST(i.InvoiceTotal * (30 + i.Id % 40) / 100.0 AS decimal(12,2))
FROM Invoices i WHERE i.InvoiceStatus = 'PART_PAID';

-- Money taken back by the bank, voided entries, and transfers not yet cleared.
INSERT Payments
SELECT i.Id, i.InvoiceDate, 'CARD', 'CHARGEBACK', i.CurrencyCode, i.InvoiceTotal
FROM Invoices i JOIN Customers c ON c.Id = i.CustomerId WHERE i.InvoiceStatus = 'SENT' AND c.CustomerType = 'RETAIL';
INSERT Payments
SELECT i.Id, i.InvoiceDate, 'BANK', IIF(i.Id % 2 = 0, 'VOIDED', 'PENDING'), i.CurrencyCode, i.InvoiceTotal
FROM Invoices i JOIN Customers c ON c.Id = i.CustomerId WHERE i.InvoiceStatus = 'SENT' AND c.CustomerType = 'BUSINESS' AND i.Id % 3 = 0;
-- Cancelled after paying: the money is refunded below.
INSERT Payments
SELECT i.Id, i.InvoiceDate, 'CARD', 'SUCCEEDED', i.CurrencyCode, i.InvoiceTotal
FROM Invoices i WHERE i.InvoiceStatus = 'CANCELLED';

CREATE INDEX IX_Payments_InvoiceId ON Payments (InvoiceId);
CREATE INDEX IX_Invoices_OrderId ON Invoices (OrderId);

---------------------------------------------------------------- delivery
INSERT Carriers
SELECT n, CONCAT(CHOOSE(a % 6 + 1, N'Royal Mail', N'DPD', N'Evri', N'DHL', N'UPS', N'FedEx'), N' service ', n),
    CHOOSE(b % 3 + 1, 'STANDARD', 'EXPRESS', 'NEXT_DAY'), CHOOSE(c % 4 + 1, 'GB', 'US', 'DE', 'FR')
FROM #n WHERE n <= 1000;

-- PromisedDate is five days after the order. Waiting orders have a shipment that has not left.
INSERT Shipments (OrderId, CarrierId, WarehouseId, TrackingNumber, ShipmentStatus, PromisedDate, ShippedDate, DeliveredDate)
SELECT o.Id, x.a % 1000 + 1, x.b % 6 + 1, CONCAT('TRK', 5000000 + o.Id),
    CASE WHEN o.OrderStatus IN ('PAID', 'PACKING') THEN 'PENDING' WHEN o.OrderStatus = 'DELIVERED' THEN 'DELIVERED'
         WHEN x.d % 10 = 0 THEN 'LOST' ELSE 'SHIPPED' END,
    DATEADD(day, 5, o.OrderDate),
    IIF(o.OrderStatus IN ('SHIPPED', 'DELIVERED'), IIF(DATEADD(day, 1 + x.c % 3, o.OrderDate) > @today, @today, DATEADD(day, 1 + x.c % 3, o.OrderDate)), NULL),
    -- About one delivery in ten arrives after the promised date.
    IIF(o.OrderStatus = 'DELIVERED', IIF(DATEADD(day, IIF(x.e % 10 = 0, 7 + x.a % 6, 3 + x.a % 3), o.OrderDate) > @today, @today,
        DATEADD(day, IIF(x.e % 10 = 0, 7 + x.a % 6, 3 + x.a % 3), o.OrderDate)), NULL)
FROM Orders o JOIN #o x ON x.Id = o.Id
WHERE o.OrderStatus IN ('PAID', 'PACKING', 'SHIPPED', 'DELIVERED')
ORDER BY o.Id;

INSERT ShipmentItems (ShipmentId, OrderItemId, Quantity)
SELECT s.Id, i.Id, i.Quantity FROM Shipments s JOIN OrderItems i ON i.OrderId = s.OrderId WHERE s.ShippedDate IS NOT NULL ORDER BY i.Id;

---------------------------------------------------------------- returns and refunds
INSERT Returns
SELECT CAST(ROW_NUMBER() OVER (ORDER BY o.Id) AS int), o.Id,
    IIF(DATEADD(day, 8 + x.a % 20, o.OrderDate) > @today, @today, DATEADD(day, 8 + x.a % 20, o.OrderDate)),
    CASE WHEN DATEDIFF(day, o.OrderDate, @today) <= 45 THEN CHOOSE(x.b % 4 + 1, 'REQUESTED', 'APPROVED', 'RECEIVED', 'REFUNDED')
         WHEN x.b % 12 = 0 THEN 'REJECTED' WHEN x.b % 25 = 0 THEN 'RECEIVED' ELSE 'REFUNDED' END,
    CHOOSE(x.c % 5 + 1, N'Damaged', N'Wrong item', N'Not as described', N'Changed mind', N'Arrived late')
FROM Orders o JOIN #o x ON x.Id = o.Id
WHERE o.OrderStatus = 'DELIVERED' AND x.e % 6 = 1;

INSERT ReturnItems (ReturnId, OrderItemId, Quantity, RefundAmount)
SELECT r.Id, i.Id, 1, i.UnitPrice
FROM Returns r CROSS APPLY (SELECT TOP (1) * FROM OrderItems WHERE OrderId = r.OrderId ORDER BY Id) i
ORDER BY r.Id;

INSERT Refunds (PaymentId, ReturnId, RefundDate, RefundStatus, CurrencyCode, Amount)
SELECT p.Id, r.Id, IIF(DATEADD(day, 5, r.RequestDate) > @today, @today, DATEADD(day, 5, r.RequestDate)), 'COMPLETED', p.CurrencyCode,
    IIF(t.RefundAmount > p.Amount, p.Amount, t.RefundAmount)
FROM Returns r
JOIN ReturnItems t ON t.ReturnId = r.Id
JOIN Invoices i ON i.OrderId = r.OrderId
CROSS APPLY (SELECT TOP (1) * FROM Payments WHERE InvoiceId = i.Id AND PaymentStatus = 'SUCCEEDED' ORDER BY Id) p
WHERE r.ReturnStatus = 'REFUNDED';

INSERT Refunds (PaymentId, ReturnId, RefundDate, RefundStatus, CurrencyCode, Amount)
SELECT p.Id, NULL, i.InvoiceDate, IIF(p.Id % 9 = 0, 'PENDING', 'COMPLETED'), p.CurrencyCode, p.Amount
FROM Payments p JOIN Invoices i ON i.Id = p.InvoiceId
WHERE i.InvoiceStatus = 'CANCELLED' AND p.PaymentStatus = 'SUCCEEDED';

---------------------------------------------------------------- buying from suppliers
SELECT Id = n, SupplierId = a % 1000 + 1, a, b, c, d, Age = 720 - (n * 720 / 1600), Status = CAST('' AS varchar(20))
INTO #p FROM #n WHERE n <= 1600;
UPDATE #p SET Status = CASE
    WHEN b % 40 = 0 THEN 'CANCELLED'
    WHEN Age <= 5 THEN IIF(c % 2 = 0, 'DRAFT', 'SENT')
    WHEN Age <= 30 THEN CHOOSE(c % 3 + 1, 'SENT', 'PARTIALLY_RECEIVED', 'RECEIVED')
    WHEN c % 50 = 0 THEN 'SENT'                  -- long overdue
    WHEN c % 50 = 1 THEN 'PARTIALLY_RECEIVED'
    ELSE 'RECEIVED' END;

INSERT PurchaseOrders
SELECT p.Id, CONCAT('PO-', 20000 + p.Id), p.SupplierId, p.a % 6 + 1, DATEADD(day, -p.Age, @today),
    DATEADD(day, s.LeadTimeDays - p.Age, @today),
    IIF(p.Status = 'RECEIVED', IIF(DATEADD(day, s.LeadTimeDays + (p.d % 9) - 3 - p.Age, @today) > @today, @today,
        DATEADD(day, s.LeadTimeDays + (p.d % 9) - 3 - p.Age, @today)), NULL),
    p.Status, 'GBP', 0
FROM #p p JOIN Suppliers s ON s.Id = p.SupplierId;

INSERT PurchaseOrderItems
SELECT x.n, po.Id, pr.Id, q.Ordered,
    CASE po.PoStatus WHEN 'RECEIVED' THEN q.Ordered WHEN 'PARTIALLY_RECEIVED' THEN q.Ordered / 2 ELSE 0 END, pr.UnitCost
FROM #n x
JOIN PurchaseOrders po ON po.Id = (x.n - 1) % 1600 + 1
JOIN Products pr ON pr.Id = x.a % 1500 + 1
CROSS APPLY (SELECT Ordered = 10 + x.b % 90) q
WHERE x.n <= 4800;

UPDATE po SET PoTotal = t.Total
FROM PurchaseOrders po
JOIN (SELECT PurchaseOrderId, Total = SUM(QuantityOrdered * UnitCost) FROM PurchaseOrderItems GROUP BY PurchaseOrderId) t ON t.PurchaseOrderId = po.Id;

INSERT SupplierInvoices
SELECT CAST(ROW_NUMBER() OVER (ORDER BY po.Id) AS int), CONCAT('SINV-', 30000 + po.Id), po.Id, po.SupplierId,
    d.InvoiceDate, DATEADD(day, s.PaymentTermsDays, d.InvoiceDate),
    CASE WHEN po.Id % 45 = 0 THEN 'DISPUTED'
         WHEN DATEADD(day, s.PaymentTermsDays, d.InvoiceDate) >= @today THEN 'UNPAID'
         WHEN po.Id % 14 = 0 THEN 'UNPAID' WHEN po.Id % 11 = 0 THEN 'PART_PAID' ELSE 'PAID' END,
    po.CurrencyCode, t.Total
FROM PurchaseOrders po
JOIN Suppliers s ON s.Id = po.SupplierId
JOIN (SELECT PurchaseOrderId, Total = SUM(QuantityReceived * UnitCost) FROM PurchaseOrderItems GROUP BY PurchaseOrderId) t ON t.PurchaseOrderId = po.Id
CROSS APPLY (SELECT InvoiceDate = ISNULL(po.ReceivedDate, IIF(po.ExpectedDate > @today, @today, po.ExpectedDate))) d
WHERE t.Total > 0;

INSERT SupplierPayments (SupplierInvoiceId, PaymentDate, Amount)
SELECT Id, IIF(DueDate > @today, @today, DueDate), IIF(InvoiceStatus = 'PAID', InvoiceTotal, CAST(InvoiceTotal * 0.4 AS decimal(12,2)))
FROM SupplierInvoices WHERE InvoiceStatus IN ('PAID', 'PART_PAID') ORDER BY Id;

---------------------------------------------------------------- stock movements
INSERT StockMovements (ProductId, WarehouseId, MovementDate, MovementType, Quantity)
SELECT i.ProductId, s.WarehouseId, s.ShippedDate, 'SALE', -t.Quantity
FROM ShipmentItems t JOIN Shipments s ON s.Id = t.ShipmentId JOIN OrderItems i ON i.Id = t.OrderItemId;
INSERT StockMovements (ProductId, WarehouseId, MovementDate, MovementType, Quantity)
SELECT i.ProductId, po.WarehouseId, ISNULL(po.ReceivedDate, IIF(po.ExpectedDate > @today, @today, po.ExpectedDate)), 'PURCHASE', i.QuantityReceived
FROM PurchaseOrderItems i JOIN PurchaseOrders po ON po.Id = i.PurchaseOrderId WHERE i.QuantityReceived > 0;
INSERT StockMovements (ProductId, WarehouseId, MovementDate, MovementType, Quantity)
SELECT i.ProductId, 1, r.RequestDate, 'RETURN', t.Quantity
FROM ReturnItems t JOIN Returns r ON r.Id = t.ReturnId JOIN OrderItems i ON i.Id = t.OrderItemId
WHERE r.ReturnStatus IN ('RECEIVED', 'REFUNDED');
INSERT StockMovements (ProductId, WarehouseId, MovementDate, MovementType, Quantity)
SELECT a % 1500 + 1, b % 6 + 1, DATEADD(day, -(c % 700), @today), 'ADJUSTMENT', (d % 11) - 5
FROM #n WHERE n <= 1200;

---------------------------------------------------------------- subscriptions
INSERT SubscriptionPlans
SELECT x.n, CONCAT(N'Subscribe and save: ', p.Name), p.Id, IIF(x.a % 5 = 0, 'YEARLY', 'MONTHLY'),
    CAST(p.UnitPrice * IIF(x.a % 5 = 0, 10, 0.9) AS decimal(10,2)), IIF(x.b % 15 = 0 OR p.IsDiscontinued = 1, 0, 1)
FROM #n x JOIN Products p ON p.Id = x.n
WHERE x.n <= 1000;

INSERT Subscriptions
SELECT n, a % 3000 + 1, b % 1000 + 1, start,
    CASE status WHEN 'CANCELLED' THEN NULL WHEN 'PAUSED' THEN NULL WHEN 'PAST_DUE' THEN DATEADD(day, -(c % 25) - 1, @today) ELSE DATEADD(day, c % 30, @today) END,
    IIF(status = 'CANCELLED', DATEADD(day, DATEDIFF(day, start, @today) / 2, start), NULL), status
FROM (SELECT n, a, b, c, start = DATEADD(day, -IIF(d % 20 = 0, e % 12, 20 + e % 600), @today),
             status = CASE WHEN d % 20 = 0 THEN 'TRIAL' WHEN d % 100 < 68 THEN 'ACTIVE' WHEN d % 100 < 76 THEN 'PAUSED'
                           WHEN d % 100 < 84 THEN 'PAST_DUE' ELSE 'CANCELLED' END
      FROM #n WHERE n <= 2200) x;

-- One charge for each billing period since the start. The latest one of a past-due subscription failed.
INSERT SubscriptionCharges (SubscriptionId, ChargeDate, ChargeStatus, CurrencyCode, Amount)
SELECT s.Id, DATEADD(day, k.n * step.Days, s.StartDate),
    CASE WHEN s.SubscriptionStatus = 'PAST_DUE' AND k.n = (DATEDIFF(day, s.StartDate, @today)) / step.Days THEN 'FAILED'
         WHEN DATEADD(day, k.n * step.Days, s.StartDate) = @today THEN 'PENDING'
         WHEN (s.Id + k.n) % 37 = 0 THEN 'FAILED' ELSE 'PAID' END,
    'GBP', p.Price
FROM Subscriptions s
JOIN SubscriptionPlans p ON p.Id = s.PlanId
CROSS APPLY (SELECT Days = IIF(p.BillingCycle = 'YEARLY', 365, 30)) step
JOIN (SELECT n = n - 1 FROM #n WHERE n <= 25) k
    ON DATEADD(day, k.n * step.Days, s.StartDate) <= ISNULL(s.CancelledDate, @today)
WHERE s.SubscriptionStatus <> 'TRIAL'
ORDER BY s.Id, k.n;

---------------------------------------------------------------- finance
INSERT LedgerAccounts
SELECT n, CONCAT(n, '000'), CHOOSE(n, N'Bank', N'Money owed by customers', N'Product sales', N'Cost of goods', N'Money owed to suppliers',
                                   N'Tax', N'Shipping costs', N'Marketing', N'Salaries', N'Office and other'),
    CHOOSE(n, 'ASSET', 'ASSET', 'INCOME', 'EXPENSE', 'LIABILITY', 'LIABILITY', 'EXPENSE', 'EXPENSE', 'EXPENSE', 'EXPENSE'), NULL
FROM #n WHERE n <= 10;
INSERT LedgerAccounts
SELECT n, CONCAT(p.Id, '-', n), CONCAT(p.Name, N' / cost centre ', n), p.AccountType, p.Id
FROM #n JOIN LedgerAccounts p ON p.Id = n % 10 + 1
WHERE n BETWEEN 11 AND 1000;

-- Each invoice: owed by the customer, earned as sales. Each payment received: into the bank, no longer owed.
INSERT JournalEntries
SELECT Id, InvoiceDate, CONCAT(N'Invoice ', InvoiceNumber), Id, NULL
FROM Invoices WHERE InvoiceStatus NOT IN ('DRAFT', 'CANCELLED', 'VOID') AND IsDeleted = 0;
INSERT JournalEntries
SELECT 100000 + p.Id, p.PaymentDate, CONCAT(N'Payment for ', i.InvoiceNumber), i.Id, p.Id
FROM Payments p JOIN Invoices i ON i.Id = p.InvoiceId
WHERE p.PaymentStatus = 'SUCCEEDED' AND i.InvoiceStatus NOT IN ('DRAFT', 'CANCELLED', 'VOID') AND i.IsDeleted = 0;

INSERT JournalLines (JournalEntryId, LedgerAccountId, CurrencyCode, Debit, Credit)
SELECT j.Id, line.Account, i.CurrencyCode, IIF(line.IsDebit = 1, m.Amount, 0), IIF(line.IsDebit = 0, m.Amount, 0)
FROM JournalEntries j
JOIN Invoices i ON i.Id = j.InvoiceId
LEFT JOIN Payments p ON p.Id = j.PaymentId
CROSS APPLY (SELECT Amount = ISNULL(p.Amount, i.InvoiceTotal)) m
CROSS APPLY (VALUES (IIF(j.PaymentId IS NULL, 2, 1), 1), (IIF(j.PaymentId IS NULL, 3, 2), 0)) line(Account, IsDebit)
ORDER BY j.Id;

INSERT Expenses
SELECT n, 11 + a % 990, b % 1000 + 1, DATEADD(day, -(c % 720), @today),
    CHOOSE(d % 6 + 1, N'Online advertising', N'Packaging', N'Courier charges', N'Software', N'Travel', N'Repairs'),
    CASE WHEN c % 720 <= 20 THEN IIF(e % 2 = 0, 'SUBMITTED', 'APPROVED') WHEN e % 30 = 0 THEN 'REJECTED' ELSE 'PAID' END,
    'GBP', CAST((e % 200000) / 100.0 + 5 AS decimal(12,2))
FROM #n WHERE n <= 1800;

---------------------------------------------------------------- service
INSERT ProductReviews
SELECT x.n, i.ProductId, o.CustomerId, IIF(DATEADD(day, 7 + x.a % 30, o.OrderDate) > @today, @today, DATEADD(day, 7 + x.a % 30, o.OrderDate)),
    CASE WHEN x.b % 100 < 6 THEN 1 WHEN x.b % 100 < 12 THEN 2 WHEN x.b % 100 < 25 THEN 3 WHEN x.b % 100 < 55 THEN 4 ELSE 5 END,
    IIF(x.c % 15 = 0, 0, 1)
FROM #n x
JOIN OrderItems i ON i.Id = x.n * 7
JOIN Orders o ON o.Id = i.OrderId
WHERE x.n <= 3000;

INSERT SupportTickets
SELECT x.n, o.CustomerId, IIF(x.a % 5 = 0, NULL, o.Id), IIF(x.b % 20 = 0, NULL, x.b % 1000 + 1),
    opened.OnDate, DATEADD(day, IIF(x.c % 4 = 0, 1, 3), opened.OnDate),
    IIF(st.Status IN ('RESOLVED', 'CLOSED'), IIF(DATEADD(day, x.d % 6, opened.OnDate) > @today, @today, DATEADD(day, x.d % 6, opened.OnDate)), NULL),
    CHOOSE(x.c % 4 + 1, 'URGENT', 'HIGH', 'NORMAL', 'LOW'), st.Status
FROM #n x
JOIN Orders o ON o.Id = x.n * 4
CROSS APPLY (SELECT OnDate = IIF(DATEADD(day, x.e % 10, o.OrderDate) > @today, @today, DATEADD(day, x.e % 10, o.OrderDate))) opened
CROSS APPLY (SELECT Status = CASE WHEN DATEDIFF(day, opened.OnDate, @today) <= 20 THEN CHOOSE(x.d % 3 + 1, 'OPEN', 'PENDING', 'RESOLVED')
                                  WHEN x.d % 60 = 0 THEN 'OPEN' WHEN x.d % 2 = 0 THEN 'RESOLVED' ELSE 'CLOSED' END) st
WHERE x.n <= 2500;
GO
