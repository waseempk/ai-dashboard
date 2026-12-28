# Architecture

Versions and licences were checked on 24 December 2026. "Not verified" means I could not confirm it.

## Components

```mermaid
flowchart LR
  B[Browser] <--> UI[Blazor UI]
  UI --> APP[Application services]
  APP --> AN[Schema analyser]
  APP --> CARD[Card engine]
  APP --> AI[AI provider interface]
  APP --> STORE[(SQLite app storage)]
  SCHED[Refresh timer] --> CARD
  AN --> PROV[Database provider interface]
  CARD --> COMP[SQL compiler] --> GUARD[Query guard] --> PROV
  PROV --> DB[(User database, read-only)]
  AI --> LLM[Claude API]
```

| Component | Job | Must not |
|---|---|---|
| Schema analyser | Read metadata, rank tables | Read full tables |
| AI provider | Turn schema into card definitions | See secrets or rows |
| Card engine | Validate, compile, run, store results | Call the AI during refresh |
| SQL compiler | Definition to SQL for one dialect | Accept SQL text from anyone |
| Query guard | Check every statement before it runs | Be bypassable: it is the only path to execution |
| Database provider | Connect, read catalog, run guarded queries | Expose a raw "run this text" method |

## Data flow

```mermaid
sequenceDiagram
  participant U as User
  participant A as App
  participant D as Database
  participant L as AI
  U->>A: Connection details
  A->>D: Test, check write rights
  A->>D: Read catalog and statistics
  A->>U: Preview of what will be sent
  U->>A: Agree
  A->>L: Names, types, links
  L-->>A: Card definitions and questions
  A->>A: Validate and compile
  A->>D: Guarded SELECT queries
  A->>U: Cards to confirm
  U->>A: Looks right, Fix or Remove
  Note over A,D: Later refreshes use saved definitions, no AI
```

## Folder structure

```
AIDashboards.sln
  src/
    AIDashboards.Web/            Blazor UI, sign-in, refresh timer, Windows service host
    AIDashboards.Core/           card definition, validation, confidence, interfaces
    AIDashboards.Data/           app storage (EF Core, SQLite), secret protection
    AIDashboards.Ai.Claude/      prompts, schemas, Claude client
    AIDashboards.Db/             shared compiler and guard logic
    AIDashboards.Db.SqlServer/
    AIDashboards.Db.PostgreSql/
    AIDashboards.Db.MySql/       also MariaDB
    AIDashboards.Db.Sqlite/
  tests/
    AIDashboards.UnitTests/
    AIDashboards.DbTests/        real servers in containers
    AIDashboards.AccuracyTests/  known databases, known answers
  samples/                       sample SQLite database and its cards
  installer/
```

Adding a database means one new `Db.*` project that implements `IDatabaseProvider`: connect, check rights, read catalog, compile dialect, guard, execute.

## Technology choices

### Runtime

.NET 10 (LTS, patch 10.0.16) and .NET 11 (STS, 11.0.1) both end support on 14 November 2028 ([policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core)). **Choose .NET 10**: same end date, more settled. Plan a move to the next LTS.

### User interface

| Option | For | Against |
|---|---|---|
| **Blazor Web App, Interactive Server** ([docs](https://learn.microsoft.com/en-us/aspnet/core/blazor/components/render-modes)) | All C#. No separate API. Secrets stay on the server. | Needs a live connection to the app |
| Blazor WebAssembly + API | Works with a poor connection | More layers and a larger download, no benefit here |
| React + ASP.NET Core API | Largest UI ecosystem | Second language and build chain |

**Choose Blazor Interactive Server.** One user on a local or nearby server makes its weakness small. Component library: [MudBlazor](https://www.nuget.org/packages/MudBlazor) 9.17.0, MIT. Alternative: [Radzen.Blazor](https://www.nuget.org/packages/Radzen.Blazor) 13.8.2, MIT.

### Charts

| Option | Licence | Notes |
|---|---|---|
| **MudBlazor built-in charts** | MIT | No extra dependency. Feature depth not verified: check in milestone 1. |
| [Apache ECharts](https://echarts.apache.org/en/download.html) 6.1.0 ([release](https://github.com/apache/echarts/releases/latest)) with our own small interop | Apache 2.0 | Rich. We write and keep the wrapper. |
| [Blazor-ApexCharts](https://www.nuget.org/packages/Blazor-ApexCharts) 8.0.0 | Wrapper MIT, ApexCharts.js has [its own terms](https://apexcharts.com/license/) | Easy, but see below |

ApexCharts is free below a revenue limit ($2M, and $1M from 1 February 2027). Shipping a product in which users build or configure charts needs a paid OEM licence. That describes this product. **Do not use it.**

**Choose MudBlazor charts.** Put them behind our own `ChartCard` component so ECharts can replace them.

### App storage

| Option | For | Against |
|---|---|---|
| **SQLite + [EF Core](https://www.nuget.org/packages/Microsoft.EntityFrameworkCore.Sqlite)** (MIT) | One file, easy backup, migrations, already needed for samples. SQLite is [public domain](https://www.sqlite.org/copyright.html). | One writer at a time, fine for one user |
| SQL Server Express | Familiar to you | A second install for the user |
| JSON files | Very simple | No safe updates or migrations |

**Choose SQLite.** Use the EF Core 10 line with .NET 10.

### Database access

| Database | Driver | Version, licence |
|---|---|---|
| SQL Server | [Microsoft.Data.SqlClient](https://www.nuget.org/packages/Microsoft.Data.SqlClient) | 8.0.0, MIT |
| PostgreSQL | [Npgsql](https://www.nuget.org/packages/Npgsql) | 11.0.0, PostgreSQL licence. Tested here on .NET 10 with PostgreSQL 17. |
| MySQL, MariaDB | [MySqlConnector](https://www.nuget.org/packages/MySqlConnector) | 3.0.0, MIT |
| SQLite | [Microsoft.Data.Sqlite](https://www.nuget.org/packages/Microsoft.Data.Sqlite) | MIT, use the 10 line |

Query execution: [Dapper](https://www.nuget.org/packages/Dapper) 2.1.100 (Apache 2.0). EF Core is not used for user databases, because their shape is unknown.

### Schema reading

| Option | For | Against |
|---|---|---|
| **Our own catalog queries** | Exact control of cost. Row counts from statistics. | Four sets of queries |
| [DatabaseSchemaReader](https://www.nuget.org/packages/DatabaseSchemaReader) 2.22.0 (MS-PL) | Many databases ready | Less control of load and statistics |
| ADO.NET `GetSchema` | Built in | Differs by driver, weak on keys |

**Choose our own queries.**

### SQL parsing

| Database | Recommended | Other choice |
|---|---|---|
| SQL Server | [ScriptDom](https://www.nuget.org/packages/Microsoft.SqlServer.TransactSql.ScriptDom) 180.154.0, MIT, Microsoft's parser | SqlParserCS |
| PostgreSQL | [pgsqlparser](https://www.nuget.org/packages/pgsqlparser) 2.1.0, MIT, uses PostgreSQL 18.6's parser ([source](https://github.com/mysticmind/pgsqlparser-dotnet)) | SqlParserCS |
| MySQL, MariaDB | [SqlParserCS](https://www.nuget.org/packages/SqlParserCS) 0.6.5, MIT | An ANTLR MySQL grammar (more work) |
| SQLite | SqlParserCS, plus read-only file mode | |

SqlParserCS is a community port. Its last stable release was April 2025. It is the weakest link, so the guard rejects anything it cannot parse fully.

### AI provider

| Option | For | Against |
|---|---|---|
| **Claude** ([C# SDK](https://platform.claude.com/docs/en/cli-sdks-libraries/sdks/csharp), [NuGet](https://www.nuget.org/packages/Anthropic) 13.25.0, Apache 2.0) | Schema-constrained output, official SDK | Paid, data leaves the machine |
| OpenAI ([SDK](https://www.nuget.org/packages/OpenAI) 2.15.0, MIT) | Similar prices and features | Same privacy trade-off |
| Local model with [Ollama](https://docs.ollama.com/capabilities/structured-outputs) (MIT) | Nothing leaves the machine, no fee | Needs strong hardware. Quality for this task not verified. |

**Choose Claude.** I am made by Anthropic, so weigh this advice with that in mind and compare on your test databases.

OpenAI was added later as a second choice. Claude stays the default; each service keeps its own key.

The interface is our own, not [`IChatClient`](https://learn.microsoft.com/en-us/dotnet/ai/microsoft-extensions-ai). We need two task methods, not a chat:

```
SelectTables(schemaSummary)      -> table ids
ProposeCards(schema, request?)   -> card definitions and questions
```

### Packaging

| Option | For | Against |
|---|---|---|
| **Self-contained app + [Inno Setup](https://jrsoftware.org/isorder.php) installer, Windows service** ([service docs](https://learn.microsoft.com/en-us/dotnet/core/extensions/windows-service)) | Double-click install, no .NET needed, refresh runs after restart | Windows only |
| Docker Compose | Easy on Linux servers | Hard for non-experts. Docker Desktop is [paid for larger companies](https://docs.docker.com/subscription/desktop-license/). |
| [Velopack](https://github.com/velopack/velopack) (MIT) | Built-in updates | Made for desktop apps. Service support not verified. |

**Choose Inno Setup.** It asks commercial users with more than $5,000 yearly revenue to buy a licence. It is a request, not a strict requirement. Price not verified.

The installer installs the service, binds to `localhost`, and adds a Start menu shortcut to the browser address. An upgrade keeps the data folder and backs up the SQLite file first.

**Signing** ([Microsoft's comparison](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/code-signing-options)):

| Option | Cost | Limit |
|---|---|---|
| Azure Artifact Signing | about $9.99 a month | Organisations: US, Canada, EU, UK. People: US and Canada only. |
| OV certificate | $150 to $300 a year | Worldwide, needs a hardware key or cloud HSM |

Either way Windows may warn until the app earns reputation.

## Key decisions

| # | Decision | Reason |
|---|---|---|
| D1 | Card definition, not AI SQL ([comparison](04-ai-design.md#direct-sql-or-card-definition)) | Checkable, portable, explainable |
| D2 | Plain-language rule is generated by code | It cannot disagree with the query |
| D3 | Refresh never calls the AI | Stable numbers, no running cost |
| D4 | Guard checks even our own SQL | A compiler bug must not become a write |
| D5 | Only totals are stored, not rows | Less sensitive data at rest |
| D6 | Modular single app | One developer, one install |

## Changes after approval (25 December 2026)

- **Status names.** With the owner's permission, shown line by line first, the names held by status and type columns and their lookup tables are sent (at most 20 per column, 30 characters each). The AI picks which match "unpaid", "waiting" and so on; the app accepts a pick only if every value was in what it sent, and the owner approves the card.
- **Links.** Links the database declares and strong guesses are used without asking; a doubtful one is asked about when a card needs it ([04](04-ai-design.md#missing-foreign-keys-and-unclear-names)). An administrator can reject or add links under Tables and links.
- **Dashboard.** Named sections and drag-and-drop ordering (drag-and-drop was outside the first version).

## Users, sharing, several databases and AI agents (25 December 2026)

Asked for by the owner; teams and roles were out of scope in the first brief.

- **Users.** Viewer, Editor, Admin. Services check the signed-in person on every call, not only the pages. A card has an owner; only they change or share it. `CardPlace` holds each person's section and order. A sign-in ends when the account is switched off or its password or role changes. Upgrading makes the old single account `admin`.
- **Access per database.** `ConnectionAccess` lists the databases a person may use; administrators may use all. `Access.cs` holds the rule and every service uses it. A new database or Editor starts with none, and an upgrade gave each Editor the databases connected at the time. Losing access stops new cards and hides the person's own cards from it, without deleting them; people they shared a card with keep it and it keeps refreshing. A shared card needs no access: sharing is its owner's decision.
- **Logins that can write.** A server administrator's login is only saved after the name of the database is typed; the service refuses it otherwise. Administrators see a reminder on the dashboard, which cannot be closed, while any login can write. The timer asks each server again once a day what its login may do, and records a change in the audit log.
- **Audit log.** `Audit.Add` saves an entry together with the change it describes: sign-ins, people, sharing, databases and AI settings. No passwords, keys or data values. Failed sign-ins close together are one entry with a count, and a name that does not exist is not written down. Entries go after 365 days. The page only reads.
- **Sharing** puts a card on chosen people's dashboards. They see the same results, read with the app's database login. `CardPlace.WithRows` says whether the owner also shared the records and the query; new shares start with totals only, and shares from before kept their records. The service refuses both, so hiding them on the page is not the protection.
- **Moving cards.** An administrator can give one card or all cards of a person to another Editor who may use the database. Sharing stays as it was, and the old owner keeps the totals only. Switching off an account that owns cards offers this.
- **Backup.** `BackupService` copies the app database, takes the secrets out and hands over one file. Restoring checks and upgrades it in a work folder, keeps a copy of the present data (`app.db.before-restore-…`, five are kept) and then replaces the contents in one step while the app runs. All sign-ins end. Saved passwords are used again only for the same server, port and login on the same computer.
- **Editing.** An approved card stays in use while its owner edits it. The edit has its own proposal versions and `Card.DraftReviewJson`; approving makes them the version in use, cancelling deletes them.
- **Light and dark.** `theme.js` runs before the page is drawn and sets `data-dark` on the page, from the system or the choice kept in the browser. All colours are variables at the top of `app.css`, for the pages and for MudBlazor.
- **Several databases.** Each card reads one. No query joins two.
- **AI.** A full round of suggestions is three requests: attention analyst, trends analyst, reviewer. The reviewer gets the same names and the proposals, no rows or results. The app's own checks still decide.
- **Monthly AI limit.** One limit for the app, in estimated dollars, with a second one for requests whose cost is not known. Every request is saved before it is sent, under a lock that also checks the limit, so requests sent together are all counted. The request that reaches the limit is finished. Removing a database removes its record of requests, and so what they cost.
- **Network.** Unchanged: only this computer by default. Opening it needs HTTPS, `Urls` and `AllowedHosts`.

## Guided card setup (25 December 2026)

Suggest cards works in three steps, each corrected by the owner: the kind of system, the things the business tracks, and what to show. The five most important things are ticked and the rest wait under "Show more"; only the tables of ticked ones, and those they point to, are studied and sent. Identifying the system is one extra AI request with table and column names only. The result is stored per database (`Answers`, topic `profile`) and is passed to the analysts and reviewer as data. Steps 1 and 2 are the administrator's; editors start at step 3. Cards still reach the dashboard only after the owner approves them.
