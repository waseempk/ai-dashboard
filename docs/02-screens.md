# Screens

Plain words only. No table or column names appear unless the user opens "Details".

## First run

```
+--------------------------------------------------+
|  Welcome to AI Dashboards                        |
|  Choose a password for this app                  |
|  Password   [______________]                     |
|  Repeat     [______________]                     |
|                                       [Continue] |
+--------------------------------------------------+
```

## 1. Connect

```
+--------------------------------------------------+
|  Connect your database                           |
|  Type     (o) SQL Server  ( ) PostgreSQL         |
|           ( ) MySQL / MariaDB                    |
|  Server   [__________]   Port [_____]            |
|  Database [__________]                           |
|  User     [__________]   Password [_______]      |
|  > Advanced (encryption, certificate)            |
|  > How to create a safe read-only login [Copy]   |
|                        [Test connection] [Next]  |
|  ---------------- or ------------------          |
|  [ Try with sample data ]                        |
+--------------------------------------------------+
```

Warning when the login can write:

```
! This login can change your data.
  AI Dashboards only reads, but a read-only login is much safer.
  [Show the script]   [ ] I understand, continue anyway
```

## Database settings (once, after a good test)

```
|  Dates in your database are stored as   [Local time v] |
|  Business time zone                     [__________ v] |
|  Financial year starts in               [January    v] |
```

## 2. Analyse

```
|  Studying your database                          |
|  [x] Reading tables and columns        212 found |
|  [x] Finding links between tables                |
|  [x] Choosing the important tables     48 of 212 |
|  [ ] Checking row counts and dates     31 of 48  |
|  [ ] Suggesting cards                            |
|                                        [Cancel]  |
```

Before "Suggesting cards", the first time:

```
|  What will be sent to the AI                     |
|  Table names, column names, types and links.     |
|  No values. No rows. No passwords.               |
|  [View the exact text]                           |
|                          [Cancel] [Send and go]  |
```

"Choose tables myself" is a link on this screen. It opens a searchable list with tick boxes.

## 3. Confirm

One card at a time, so the screen stays calm.

```
|  Card 1 of 7                                     |
|  Unpaid invoices                                 |
|  23 invoices    48,210.00 USD    3,100.00 EUR    |
|  Rule: Invoices where the balance is above zero, |
|  the due date is before today, and the status is |
|  not "Cancelled".                                |
|  +----------+------------+----------+---------+  |
|  | Number   | Customer   | Due      | Balance |  |
|  | INV-1042 | ...        | 3 Dec    | 900.00  |  |
|  +----------+------------+----------+---------+  |
|  > Details (tables and columns)                  |
|  [Correct]  [Fix]  [Remove]            [Skip]    |
```

A question replaces the buttons until answered:

```
|  What does Status = 3 mean?                      |
|  41 invoices have it. Examples: [show rows]      |
|  ( ) Paid  ( ) Waiting  ( ) Cancelled            |
|  ( ) Other [______]     ( ) I don't know         |
```

"I don't know" leaves the card out. Answers are remembered for all cards.

## Fix

```
|  Fix "Unpaid invoices"                           |
|  Date that makes it late   [Due date        v]   |
|  Do not count              [x] Cancelled         |
|                            [ ] Draft             |
|                            [x] Deleted records   |
|                            [ ] Test customers    |
|  Or tell us what is wrong:                       |
|  [____________________________________________]  |
|  New value: 21 invoices        [Cancel] [Save]   |
```

Lists change the definition with no AI call. The text box uses AI.

## 4. Dashboard

```
| AI Dashboards          [+ Add] [Refresh] [Settings] |
| NEEDS ATTENTION                                     |
| +----------------+ +----------------+ +-----------+ |
| | Unpaid invoices| | Late shipments | | Pending   | |
| | 23  48,210 USD | | 6              | | orders 14 | |
| | Oldest: 41 days| | Oldest: 9 days | | 2 days    | |
| | How? - 09:15   | | How? - 09:15   | | How?-09:15| |
| +----------------+ +----------------+ +-----------+ |
| All clear: Low stock                                |
|                                                     |
| OTHER                                               |
| [ Monthly sales: line chart ]                       |
```

Clicking a card opens its rows: search, sort, and "Showing first 1,000 of 4,210" when capped.

## 5. Add more

```
|  Add cards                                       |
|  Your data supports:                             |
|  [Monthly sales] [Top customers]                 |
|  [Sales by product] [New customers]              |
|  Or describe it:                                 |
|  [ Orders over 5,000 not yet shipped_______ ]    |
|                                         [Create] |
```

The new card opens in the same Confirm screen.

## Settings

Sections: Database, Refresh, AI (provider, model, key, "Test key", "What was sent"), Dates and year, Password. "Delete this database and its cards" is at the bottom and asks for confirmation.

## Empty, loading and error states

| Screen | State | What the user sees |
|---|---|---|
| Connect | Testing | "Connecting..." with Cancel |
| Connect | Cannot reach server | "We could not reach the server. Check the name, port and firewall." Technical text under "Details", with secrets removed. |
| Connect | Wrong login | "The user name or password was not accepted." |
| Connect | Untrusted certificate | What it means, and an explicit, off-by-default choice to trust it |
| Analyse | No tables visible | "This login cannot see any tables." Show the script. |
| Analyse | No AI key | "Add your AI key to get suggestions." Analysis is kept. |
| Analyse | AI failed or limit reached | What happened, when to retry, [Retry]. Analysis is kept. |
| Confirm | No suggestions | "We are not sure enough to suggest a card." [Describe one] [Choose tables] |
| Dashboard | Loading | Cards show the last value, marked "updating" |
| Dashboard | Nothing pending | "Nothing needs attention. Checked at 09:15." Lists what was checked. |
| Dashboard | Data looks old | "Nothing new in your data since 3 October. Is this the right database?" |
| Dashboard | Database offline | Last value in grey with its time, and "Cannot connect" |
| Card | Query too slow | "This took too long and was stopped." [Retry] |
| Card | Table changed | "Needs fix: the column 'DueDate' is gone." No value. [Fix] [Remove] |
| Drill-down | Zero rows | "No items. Good." |
| Add more | Not possible | "Your data does not seem to hold this." Says what is missing. |
