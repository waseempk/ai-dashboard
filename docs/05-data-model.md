# Data model

## App tables

```mermaid
erDiagram
  Connection ||--o{ SchemaSnapshot : has
  Connection ||--o{ Answer : remembers
  Connection ||--o{ Card : has
  Card ||--|{ CardVersion : has
  CardVersion ||--o{ CardResult : produces
  Connection ||--o{ AiCall : logs
```

| Table | Main columns | Notes |
|---|---|---|
| AppUser | Id, PasswordHash | One row |
| Connection | Id, Name, DbType, ProtectedSettings, TimeZone, DatesStoredAs, FinancialYearStartMonth, CanWrite, RefreshMinutes | Settings are encrypted. One in the basic version, the key allows more. |
| SchemaSnapshot | Id, ConnectionId, TakenUtc, SchemaJson, Fingerprint | Metadata only |
| Answer | Id, ConnectionId, Topic, ObjectRef, AnswerJson | "Status 3 = Cancelled", "tblTrx01 = invoices", confirmed links |
| Card | Id, ConnectionId, State, Category, SortOrder, CurrentVersionId, KnownValuesJson | State: Proposed, Confirmed, NeedsFix, CheckMe, Removed |
| CardVersion | Id, CardId, DefinitionJson, RuleText, Dependencies, ConfirmedUtc | Never edited, a change adds a version |
| CardResult | Id, CardVersionId, RunUtc, ValuesJson, ItemCount, OldestItemDate, Status, DurationMs | Totals and chart points only. Keep 90 days. |
| AiSetting | Provider, Model, ProtectedApiKey | |
| AiCall | Id, ConnectionId, Utc, Purpose, RequestJson, InputTokens, OutputTokens, Outcome | For "What was sent". No key. |

Detail rows are read from the user database when needed and are not saved. Chart labels such as customer names are saved in `ValuesJson`, so the app database is treated as sensitive.

## Card definition

A card is JSON. The AI proposes it, the user confirms it, the compiler turns it into SQL. Sent to the AI it uses ids; saved it uses real names, so a change in the database is easy to detect.

| Field | Meaning |
|---|---|
| `version` | Format version |
| `kind` | `number`, `table`, `bar`, `line` |
| `category` | `overdueMoney`, `overdueWork`, `waitingWork`, `lowStock`, `insight` |
| `source` | Main table |
| `lookups` | Many-to-one joins (invoice to customer) |
| `related` | One-to-many totals, summed per parent row before use |
| `computed` | Named values: add, subtract, multiply of columns and totals |
| `filters` | All must be true. A filter may hold `any` (a list where one must be true). |
| `measures` | `count`, `countDistinct`, `sum`, `avg`, `min`, `max` |
| `groupBy` | Column, or date column with `day`, `week`, `month`, `quarter`, `year` |
| `currency` | Column that splits money totals |
| `ageFrom` | Date used for "oldest" |
| `detail` | Columns shown in rows |
| `limit`, `sort` | For top lists |

Operators: `=`, `!=`, `<`, `<=`, `>`, `>=`, `in`, `notIn`, `isNull`, `notNull`. Values: a literal, a column, a computed name, or a date token (`today`, `startOfMonth`, `startOfFinancialYear`, with a day offset). `notIn` and `!=` keep empty values unless the definition says otherwise, and the rule text says so.

## Examples

### Unpaid invoices

Covers part payments, credit notes, cancelled and deleted records.

```json
{
  "version": 1, "kind": "number", "category": "overdueMoney",
  "source": "dbo.Invoices",
  "lookups": [{ "name": "cust", "table": "dbo.Customers",
                "on": ["CustomerId", "Id"] }],
  "related": [
    { "name": "paid", "table": "dbo.Payments", "on": ["Id", "InvoiceId"],
      "sum": "Amount",
      "filters": [{ "field": "IsVoided", "op": "=", "value": false }] },
    { "name": "credited", "table": "dbo.CreditNotes", "on": ["Id", "InvoiceId"],
      "sum": "Amount" }
  ],
  "computed": [{ "name": "balance",
                 "expr": ["InvoiceTotal", "-", "paid", "-", "credited"] }],
  "filters": [
    { "field": "balance", "op": ">", "value": 0 },
    { "field": "DueDate", "op": "<", "value": { "date": "today" } },
    { "field": "StatusId", "op": "notIn", "value": [1, 5] },
    { "field": "IsDeleted", "op": "=", "value": false },
    { "field": "cust.IsTest", "op": "=", "value": false }
  ],
  "measures": [{ "name": "count", "fn": "count" },
               { "name": "owed", "fn": "sum", "of": "balance" }],
  "currency": "CurrencyCode",
  "ageFrom": "DueDate",
  "detail": ["InvoiceNo", "cust.Name", "DueDate", "balance", "CurrencyCode"]
}
```

Rule text, built by code: "Invoices where the balance (total minus payments minus credit notes) is above 0, the due date is before today, the status is not Draft or Cancelled, not deleted, and not for a test customer."

Compiled for SQL Server:

```sql
SELECT TOP (1000) b.CurrencyCode, COUNT(*) AS [count], SUM(b.balance) AS owed,
       MIN(b.DueDate) AS oldest
FROM (
  SELECT i.CurrencyCode, i.DueDate,
         i.InvoiceTotal - COALESCE(p.amt, 0) - COALESCE(c.amt, 0) AS balance
  FROM dbo.Invoices AS i
  LEFT JOIN dbo.Customers AS cu ON cu.Id = i.CustomerId
  LEFT JOIN (SELECT InvoiceId, SUM(Amount) AS amt FROM dbo.Payments
             WHERE IsVoided = @p0 GROUP BY InvoiceId) AS p ON p.InvoiceId = i.Id
  LEFT JOIN (SELECT InvoiceId, SUM(Amount) AS amt FROM dbo.CreditNotes
             GROUP BY InvoiceId) AS c ON c.InvoiceId = i.Id
  WHERE i.DueDate < @today
    AND (i.StatusId IS NULL OR i.StatusId NOT IN (@p1, @p2))
    AND i.IsDeleted = @p3
    AND (cu.IsTest IS NULL OR cu.IsTest = @p4)
) AS b
WHERE b.balance > @p5
GROUP BY b.CurrencyCode;
```

### Pending orders

```json
{
  "version": 1, "kind": "number", "category": "waitingWork",
  "source": "dbo.Orders",
  "filters": [
    { "field": "Status", "op": "in", "value": ["NEW", "PICKING"] },
    { "field": "IsTest", "op": "=", "value": false }
  ],
  "measures": [{ "name": "count", "fn": "count" }],
  "ageFrom": "OrderDate",
  "detail": ["OrderNo", "OrderDate", "Status"]
}
```

### Late shipments

```json
{
  "version": 1, "kind": "number", "category": "overdueWork",
  "source": "dbo.Shipments",
  "filters": [
    { "field": "ShippedDate", "op": "isNull" },
    { "field": "PromisedDate", "op": "<", "value": { "date": "today" } },
    { "field": "CancelledDate", "op": "isNull" }
  ],
  "measures": [{ "name": "count", "fn": "count" }],
  "ageFrom": "PromisedDate",
  "detail": ["ShipmentNo", "PromisedDate"]
}
```

### Monthly sales

```json
{
  "version": 1, "kind": "line", "category": "insight",
  "source": "dbo.Invoices",
  "filters": [
    { "field": "StatusId", "op": "notIn", "value": [1, 5] },
    { "field": "IsDeleted", "op": "=", "value": false },
    { "field": "InvoiceDate", "op": ">=",
      "value": { "date": "startOfMonth", "offsetMonths": -11 } }
  ],
  "measures": [{ "name": "sales", "fn": "sum", "of": "InvoiceTotal" }],
  "groupBy": { "field": "InvoiceDate", "bucket": "month" },
  "currency": "CurrencyCode",
  "detail": ["InvoiceNo", "InvoiceDate", "InvoiceTotal", "CurrencyCode"]
}
```

A card to act on also shows its own past: the last good result of each day since its present version was approved, from `Results`. No query is run for it.

Months with no sales are filled with zero by the app. The period that is not over is left off the chart and told in words, such as "December so far: EUR 120.00".

## Hard data problems

| Problem | Rule |
|---|---|
| Cancelled, void, draft, deleted | Look for flags, date columns and status values. Ask once. Every exclusion appears in the rule text. |
| Test records | Exclude only on a clear flag, or when the user names the test customers. Never guess from names. |
| Duplicates | If a business number (such as InvoiceNo) repeats, warn and show examples. Ask. Never remove silently. |
| Part payments | Use `related` totals. Never join payment rows directly. |
| Refunds and credit notes | Ask how they are stored: separate table, negative rows, or status. Ask the sign. One pattern each. |
| Overpaid or negative balance | Not counted as unpaid. Shown as a warning on the card. |
| Several currencies | One total per currency. Never added together. No conversion in the basic version. |
| Time zones | The app computes `today` in the business time zone and passes it as a parameter. Timestamps stored in UTC are converted by comparing with UTC boundaries. |
| Financial year | A setting. Used by year and quarter groups. |
| Empty or stale data | If the newest date in a card's source is older than 30 days, warn next to "all clear" |

## Table changes

Each card version stores its dependencies: tables, columns and types, and the status values it knows.

| Change | Effect |
|---|---|
| Column or table removed or renamed, type changed | `NeedsFix`: no value shown, reason and [Fix] offered |
| New status value | `CheckMe`: value shown with a note and a question |
| New unrelated column or table | None |
| Query fails for another reason | Last value shown in grey with its time |

Dependencies are checked against the catalog before each refresh.
