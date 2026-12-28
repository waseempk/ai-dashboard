# Security

## Threats

| Threat | Main defences |
|---|---|
| The app writes to the database | Read-only login, query guard, read-only transaction |
| The app slows the database | Limits below |
| Text in the database steers the AI | No tools, constrained output, id-only references, code validation |
| Private data reaches the AI | Metadata only, preview, permission per column |
| Saved passwords are stolen | Encryption, file permissions, no logging |
| Someone else opens the app | Password, localhost binding |

## Read-only layers

| Layer | SQL Server | PostgreSQL | MySQL, MariaDB | SQLite |
|---|---|---|---|---|
| 1. Login rights | Required advice | Required advice | Required advice | File permissions |
| 2. Session | No full read-only session setting used | `BEGIN TRANSACTION READ ONLY` | `START TRANSACTION READ ONLY` | [`Mode=ReadOnly`](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/connection-strings) |
| 3. Query guard | Yes | Yes | Yes | Yes |
| 4. Time limit | Command timeout, `SET LOCK_TIMEOUT` | [`statement_timeout`, `lock_timeout`](https://www.postgresql.org/docs/current/runtime-config-client.html) | MySQL [`MAX_EXECUTION_TIME`](https://dev.mysql.com/doc/refman/8.4/en/optimizer-hints.html), MariaDB [`max_statement_time`](https://mariadb.com/kb/en/aborting-statements/) | Command timeout |

Also on every driver: a client command timeout, and multiple statements turned off where the driver allows it.

## Read-only login scripts

Replace names and passwords. A database administrator runs these. **The tests run the scripts the app shows, on LocalDB, PostgreSQL 17, MySQL 8.4 and MariaDB 11.4.**

### SQL Server ([roles](https://learn.microsoft.com/en-us/sql/relational-databases/security/authentication-access/database-level-roles))

```sql
CREATE LOGIN aidash_reader WITH PASSWORD = '<strong password>';
GO
USE [YourDatabase];
CREATE USER aidash_reader FOR LOGIN aidash_reader;
GRANT SELECT TO aidash_reader;
DENY INSERT, UPDATE, DELETE TO aidash_reader;
```

This does not use the `db_datareader` role: a role owns the schema of the same name, so its members can create objects there (seen on SQL Server 2025). Do not grant `EXECUTE` or any role. To hide sensitive tables, grant `SELECT` on chosen schemas instead of the whole database. Tested on SQL Server 2025 LocalDB.

### PostgreSQL 15 and later ([predefined roles](https://www.postgresql.org/docs/current/predefined-roles.html), [versions](https://www.postgresql.org/support/versioning/))

```sql
CREATE ROLE aidash_reader LOGIN PASSWORD '<strong password>'
  NOSUPERUSER NOCREATEDB NOCREATEROLE;
GRANT CONNECT ON DATABASE yourdb TO aidash_reader;
GRANT pg_read_all_data TO aidash_reader;
ALTER ROLE aidash_reader SET default_transaction_read_only = on;
ALTER ROLE aidash_reader SET statement_timeout = '30s';
```

The two settings are a safety net: a session can change them. The role's lack of write rights is the real protection. With row-level security, the reader may see no rows.

### MySQL 8.4 and 9.7 ([privileges](https://dev.mysql.com/doc/refman/8.4/en/privileges-provided.html))

```sql
CREATE USER 'aidash_reader'@'%' IDENTIFIED BY '<strong password>';
GRANT SELECT, SHOW VIEW ON yourdb.* TO 'aidash_reader'@'%';
```

Replace `%` with the app's host where possible. Never grant `FILE`.

### MariaDB ([versions](https://mariadb.org/about/#maintenance-policy))

```sql
CREATE USER 'aidash_reader'@'%' IDENTIFIED BY '<strong password>';
GRANT SELECT, SHOW VIEW ON yourdb.* TO 'aidash_reader'@'%';
GRANT USAGE ON *.* TO 'aidash_reader'@'%' WITH MAX_STATEMENT_TIME 30;
```

### SQLite

Give the app's service account read permission on the file only.

## Detecting a login that can write

Run on each test connection, without trying to write.

| Database | Check |
|---|---|
| SQL Server | Effective permissions (`fn_my_permissions`, `HAS_PERMS_BY_NAME`) at server, database, schema and object level; role membership; `EXECUTE` |
| PostgreSQL | Superuser flag; `has_table_privilege` for write rights; `has_schema_privilege` for create; ownership |
| MySQL, MariaDB | `SHOW GRANTS`, including granted roles: anything beyond `SELECT`, `SHOW VIEW`, `USAGE` |
| SQLite | Whether the file is writable by the service account |

If the check cannot decide, warn as if it can write.

## Query guard

Every statement that reads user data goes through it: cards, previews, detail rows and samples. Catalog queries are fixed text in our code.

1. Parse with the dialect's [parser](03-architecture.md#sql-parsing). A parse error means reject.
2. Exactly one statement, and it is a `SELECT`.
3. Walk the whole tree with an **allow list** of node types. Unknown node means reject.
4. No `INTO`, no `FOR UPDATE` or lock hints, no variables assigned, no data-changing CTEs.
5. Functions only from a short list (`SUM`, `COUNT`, `AVG`, `MIN`, `MAX`, `COALESCE`, date functions the compiler uses). No user-defined or system functions.
6. Only tables and columns named in the card definition. No cross-database or linked-server names.
7. No comments in the text. (MySQL runs some comment forms as code.)
8. All values are parameters. Identifiers come from the catalog and are quoted by the dialect.
9. A row limit is present.

No keyword block list is relied on. Views chosen as sources can call functions inside the database, so the login rights still matter.

## Load on the live database

| Limit | Value |
|---|---|
| Queries at once per database | 1 during analysis, 2 during refresh |
| Catalog and sample query timeout | 10 seconds |
| Card query timeout | 30 seconds |
| Card too slow three times in a row | Left out of timed refresh until refreshed by hand |
| Lock wait | 2 seconds |
| Total analysis time | 5 minutes, then stop with what it has |
| Finding tables in use | The dates in the last 20 rows, through a numeric key, of 1,000 tables at most; 2 seconds each, 1 minute together |
| Tables studied in detail | 15 for each topic and 60 together at most; a table added by hand is always kept |
| Sample size | 1,000 recent rows |
| Preview rows | 5 on cards, 1,000 in detail |
| Fastest refresh timer | 15 minutes |
| Large table (over 1,000,000 rows) | Date range and samples only through an index, otherwise skipped |

Row counts come from statistics. No `NOLOCK` or dirty reads, because they can give wrong numbers. A card that times out three times in a row pauses its timer. For heavy databases, suggest connecting to a replica or a copy.

## Secrets

| Item | How |
|---|---|
| Connection settings, API key | ASP.NET Core [Data Protection](https://learn.microsoft.com/en-us/aspnet/core/security/data-protection/configuration/overview) |
| Protection keys | Kept in the app data folder and encrypted with Windows DPAPI, set explicitly |
| Data folder | Readable by the service account and administrators only |
| App password | Salted slow hash (ASP.NET Core password hasher) |
| Logs | Never log connection strings, keys, request headers or rows. Driver errors are cleaned before logging or display. |
| Sign-in return | After signing in, only an address inside the app is opened: `AccountService.PageAfterSignIn`. |
| Backups | A copy of the data folder does not open on another machine. The app's own backup file holds no database password or AI key, also not encrypted, and is rewritten so that none is left in unused pages. It does hold totals, names and people's password hashes. After a move the secrets are typed again. A file is checked before it is restored: marker, integrity, no triggers or views, known version, an administrator. |

An administrator of the machine can still read the secrets. Say so in the help.

## Untrusted text

| Where | Defence |
|---|---|
| AI input | Names go as JSON data in the user message, cut to 128 characters, control characters removed. See [prompts](04-ai-design.md#prompts). |
| AI output | Ids only, checked against what was sent. No tools. Titles are length-limited. |
| Screen | Blazor encodes text. Never render database or AI text as HTML. |
| SQL | Quoted identifiers, parameters for values |
| Export | Cells that a spreadsheet would run as a formula are written as text |

A hostile name can at worst cause a poor suggestion, which the user sees before it is used.

## Who can open the app

- Listens on `localhost` by default.
- Password required, with a delay after failed tries: up to 30 seconds for a name from one address after three, and for an
  address after twenty. At most 3 tries for a name and 20 for an address wait at a time; more are refused. A name that does
  not exist takes as long to refuse as a real one. Guessing from many addresses at once is slowed for each address only.
- A lost administrator password is reset with a command on the computer itself, never on a web page. Anyone who can write
  to the data folder can do it. Once installed, that is the service and administrators of the computer.
- Network access is an explicit setting and requires HTTPS: the app stops at start-up when an address would answer other
  computers over plain http. Help has the steps.
- The computer's own settings are in `settings.json` in the data folder. It can hold a certificate password, which the
  folder's permissions protect.
- Allowed host names are listed, to stop DNS rebinding.
- Database connections are encrypted by default, with certificate checking.

## Privacy

What leaves the machine is listed in [04](04-ai-design.md#what-is-sent-to-the-ai). The app has no telemetry. Table and column names can themselves reveal things, so the preview is always available.
