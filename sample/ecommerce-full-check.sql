-- Checks ShopComplete and lists what a correct dashboard should roughly show today.
--   sqlcmd -S "(localdb)\MSSQLLocalDB" -E -b -I -W -i sample\ecommerce-full-check.sql
USE ShopComplete;
SET NOCOUNT ON;
DECLARE @today date = CAST(GETDATE() AS date);

PRINT '== Rows in each table';
SELECT [Table] = t.name, Rows = SUM(p.rows)
FROM sys.tables t JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0, 1)
GROUP BY t.name ORDER BY t.name;

PRINT '== Problems (every number should be 0)';
SELECT Problem, Rows FROM (
    SELECT 'Tables under 1000 rows' AS Problem, COUNT(*) AS Rows FROM
        (SELECT t.object_id FROM sys.tables t JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0, 1)
         GROUP BY t.object_id HAVING SUM(p.rows) < 1000) x
    UNION ALL SELECT 'Order total does not match its lines', COUNT(*) FROM Orders o
        CROSS APPLY (SELECT s = SUM(LineTotal) FROM OrderItems WHERE OrderId = o.Id) i
        WHERE o.Subtotal <> ISNULL(i.s, -1) OR o.OrderTotal <> o.Subtotal - o.DiscountAmount + o.TaxAmount + o.ShippingFee
    UNION ALL SELECT 'Invoice status disagrees with money received', COUNT(*) FROM Invoices i
        CROSS APPLY (SELECT s = ISNULL(SUM(Amount), 0) FROM Payments WHERE InvoiceId = i.Id AND PaymentStatus = 'SUCCEEDED') p
        WHERE (i.InvoiceStatus = 'PAID' AND p.s <> i.InvoiceTotal) OR (i.InvoiceStatus = 'PART_PAID' AND NOT (p.s > 0 AND p.s < i.InvoiceTotal))
           OR (i.InvoiceStatus IN ('SENT', 'DRAFT', 'VOID') AND p.s <> 0)
    UNION ALL SELECT 'Journal entry does not balance', COUNT(*) FROM
        (SELECT JournalEntryId FROM JournalLines GROUP BY JournalEntryId HAVING SUM(Debit) <> SUM(Credit)) x
    UNION ALL SELECT 'Purchase order total does not match its lines', COUNT(*) FROM PurchaseOrders po
        CROSS APPLY (SELECT s = SUM(QuantityOrdered * UnitCost) FROM PurchaseOrderItems WHERE PurchaseOrderId = po.Id) i
        WHERE po.PoTotal <> ISNULL(i.s, -1)
    UNION ALL SELECT 'No orders placed today', IIF(EXISTS (SELECT 1 FROM Orders WHERE OrderDate = @today), 0, 1)
    UNION ALL SELECT 'Delivered before shipped', COUNT(*) FROM Shipments WHERE DeliveredDate < ShippedDate
    UNION ALL SELECT 'Date in the future on something that happened', COUNT(*) FROM
        (SELECT PaymentDate AS d FROM Payments UNION ALL SELECT ShippedDate FROM Shipments UNION ALL SELECT DeliveredDate FROM Shipments
         UNION ALL SELECT ChargeDate FROM SubscriptionCharges UNION ALL SELECT OrderDate FROM Orders UNION ALL SELECT RefundDate FROM Refunds) x
        WHERE d > @today
) c;

PRINT '== Scenarios (test customers and deleted records left out)';
SELECT Scenario, Currency, Items, Amount FROM (
    SELECT 'Overdue customer invoices' AS Scenario, i.CurrencyCode AS Currency, COUNT(*) AS Items, SUM(i.InvoiceTotal - p.s) AS Amount
    FROM Invoices i JOIN Customers c ON c.Id = i.CustomerId
    CROSS APPLY (SELECT s = ISNULL(SUM(Amount), 0) FROM Payments WHERE InvoiceId = i.Id AND PaymentStatus = 'SUCCEEDED') p
    WHERE i.InvoiceStatus IN ('SENT', 'PART_PAID') AND i.DueDate < @today AND i.IsDeleted = 0 AND c.IsTestAccount = 0
    GROUP BY i.CurrencyCode
    UNION ALL SELECT 'Orders waiting to ship (paid or packing)', NULL, COUNT(*), NULL FROM Orders o JOIN Customers c ON c.Id = o.CustomerId
        WHERE o.OrderStatus IN ('PAID', 'PACKING') AND c.IsTestAccount = 0
    UNION ALL SELECT 'Shipments late and not yet sent', NULL, COUNT(*), NULL FROM Shipments s JOIN Orders o ON o.Id = s.OrderId JOIN Customers c ON c.Id = o.CustomerId
        WHERE s.ShippedDate IS NULL AND s.PromisedDate < @today AND c.IsTestAccount = 0
    UNION ALL SELECT 'Deliveries that arrived late', NULL, COUNT(*), NULL FROM Shipments WHERE DeliveredDate > PromisedDate
    UNION ALL SELECT 'Stock lines below reorder level', NULL, COUNT(*), NULL FROM Inventory i JOIN Products p ON p.Id = i.ProductId
        WHERE i.QuantityOnHand < i.ReorderLevel AND p.IsDiscontinued = 0
    UNION ALL SELECT 'Purchase orders overdue from suppliers', NULL, COUNT(*), NULL FROM PurchaseOrders
        WHERE PoStatus IN ('SENT', 'PARTIALLY_RECEIVED') AND ExpectedDate < @today
    UNION ALL SELECT 'Supplier bills overdue', s.CurrencyCode, COUNT(*), SUM(s.InvoiceTotal - p.s) FROM SupplierInvoices s
        CROSS APPLY (SELECT s = ISNULL(SUM(Amount), 0) FROM SupplierPayments WHERE SupplierInvoiceId = s.Id) p
        WHERE s.InvoiceStatus IN ('UNPAID', 'PART_PAID') AND s.DueDate < @today GROUP BY s.CurrencyCode
    UNION ALL SELECT 'Subscriptions past due', NULL, COUNT(*), NULL FROM Subscriptions WHERE SubscriptionStatus = 'PAST_DUE'
    UNION ALL SELECT 'Returns waiting for a refund', NULL, COUNT(*), NULL FROM Returns WHERE ReturnStatus IN ('REQUESTED', 'APPROVED', 'RECEIVED')
    UNION ALL SELECT 'Support tickets past their due date', NULL, COUNT(*), NULL FROM SupportTickets WHERE TicketStatus IN ('OPEN', 'PENDING') AND DueDate < @today
) s;
