# Product

## Users

| User | Needs | Knows SQL |
|---|---|---|
| Business owner (main user) | See what is late, unpaid or running out | No |
| Technical helper (IT person or consultant) | Create the read-only login and install the app | Yes |

The basic version has one user account. The helper uses the same account during setup.

## Problem

The data is in a business system's database. Its reports are slow to find, hard to change, or missing. The owner learns about late items too late.

## Scope

**Included:** SQL Server, PostgreSQL, MySQL, MariaDB, SQLite sample data. Provider interface for more databases. One user, one workspace, self-hosted. Number, table, bar and line cards. Manual and timed refresh. AI settings with the user's own API key.

**Later (not designed here):** payments, teams and roles, mobile apps, email alerts, scheduled reports, online apps such as QuickBooks, drag-and-drop design, writing to the connected database, currency conversion, other AI providers, Linux and Docker installers.

## User stories

| # | As a user I want to | Accepted when |
|---|---|---|
| U1 | Try the app with sample data | One click shows a filled dashboard in under 30 seconds, with no API key and no database |
| U2 | Connect my database | I choose the type, enter details and test. Errors say what to fix in plain words. |
| U3 | Be warned about a risky login | If the login can write, a warning shows the script for a read-only login. I must tick a box to continue. |
| U4 | See analysis progress | Each step shows done, running or failed. I can cancel. |
| U5 | See what will be sent to the AI | A preview shows the exact text before the first send. Nothing is sent until I agree. |
| U6 | Review suggestions | Up to 10 cards, pending items first. Each shows name, value, rule, matching rows, and "Looks right, add it", Fix, Remove. |
| U7 | Answer unclear points | One simple question at a time. A card with an open question cannot be approved. |
| U8 | Fix a wrong card | I change status meanings, date columns or exclusions with lists, or describe the change in words. The value updates before I accept. |
| U9 | See what needs attention | "Needs attention" is on top, most urgent first. Only confirmed cards appear. |
| U10 | See the rows behind a number | Clicking a card lists its rows. For number and table cards, the row count matches the card. |
| U11 | Understand a number | "How is this calculated?" shows the rule, the tables, the exclusions and the last refresh time |
| U12 | Add more cards | I see only suggestions my database supports, or I describe a card in words. Both use the confirm step. |
| U13 | Keep cards up to date | Manual refresh and a timer (off, 15 min, 1 h, daily). Refresh uses no AI. |
| U14 | Know when a card breaks | A changed table marks the card "Needs fix". No old or wrong value is shown as current. |
| U15 | Set up the AI | I enter my key, choose a model and test it. The key is never shown again. |

## Rules for urgency

"Needs attention" sorts cards in this order. The user can override with "Move up" and "Move down".

1. Overdue money (unpaid invoices past due)
2. Overdue work (late shipments)
3. Waiting work (pending orders)
4. Stock below its reorder level

Within a group, the card with the oldest item comes first. Cards with zero items move to an "All clear" line.

## Success measures

| Measure | Target for release 1 | How measured |
|---|---|---|
| Confirmed cards that are correct | At least 95% on test databases | Compare with hand-written SQL |
| Cards with a wrong value and no warning or question | 0 on test databases | Same test set |
| Databases that get at least 3 useful cards | 8 of 10 | Test databases and pilot users |
| Time from install to first confirmed dashboard | Under 15 minutes, with login ready | Watch 5 non-expert users |
| AI cost to set up one database | Under $1 | Token usage from the provider |
| Writes to a connected database | 0, ever | Tests in [07](07-build-plan.md) |

The app sends no usage data home. Measures come from tests and from watching pilot users.
