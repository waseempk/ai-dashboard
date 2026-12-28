# AI Dashboards

Connect a business database and see what needs attention today: unpaid invoices, late shipments, orders waiting, low
stock, and how sales are going. It runs on your own Windows computer, opens in the browser, and only reads your database.

The design is in [docs/](docs/00-summary.md).

## What it does

- **Cards.** The AI suggests them from table and column names, and you approve each one. The app writes the query itself,
  and shows the rule in plain words and the records behind every number.
- **Trends.** Monthly charts, how a card moved over the last 90 days, and a comparison with a week ago.
- **Several databases** on one dashboard: SQL Server, PostgreSQL, MySQL and MariaDB.
- **People.** Each person has a sign-in, the databases they may use, and their own dashboard. Cards are shared with their
  records or as totals only, and can be moved to another person.
- **Records as CSV**, for a spreadsheet.
- **For administrators.** An audit log, a monthly limit on AI spending, and backup and restore as one file.
- **Light and dark**, following the computer or chosen under your account.

What is sent to the AI is listed in [docs/04-ai-design.md](docs/04-ai-design.md#what-is-sent-to-the-ai), and how the data is
protected in [docs/06-security.md](docs/06-security.md).

## Status

Milestones 1 to 7 of [the build plan](docs/07-build-plan.md) are built, with these gaps:

- The AI part has only been run against stand-ins, never the real service.
- The installer has been built but never run, so the Windows service, its account and upgrading an installed copy
  are untested. It has to be built again for the latest changes.
- The installer is not signed. That needs a certificate.
- No pilot with real users yet.
- There are no alerts or daily emails yet.

What is done and what is left is in [the task list](docs/08-tasks.md).

Tested with SQL Server LocalDB, PostgreSQL 17, MySQL 8.4 and MariaDB 11.4.

Card suggestions need your own Claude or OpenAI API key, entered under **AI settings** in the app. Requests are billed
by the provider.

## Run

Needs the .NET 10 SDK.

    dotnet run --project src/AIDashboards.Web --launch-profile http

Open http://localhost:5141, choose a password, then "Try with sample data".
In development, data is kept in `.data/`. Delete that folder to start again: cards, connections and older copies go too.

## The app's own database

The app upgrades its own database at start-up. After changing `AppDbContext`, add a migration:

    dotnet tool restore
    dotnet ef migrations add <Name> --project src/AIDashboards.Data

Before it changes the database it copies it to `app.db.before-upgrade-<time>` in the same folder. The last five are kept.

## Sample shop database

`sample/ecommerce.sql` creates a SQL Server database named `ShopDemo`: customers, products, orders, shipments and
invoices, with dates relative to the day you run it. It stops if `ShopDemo` already exists.

    sqlcmd -S "(localdb)\MSSQLLocalDB" -E -b -i sample/ecommerce.sql

At the end it prints what a correct dashboard should show that day, so you can check your cards against it. In the app,
connect to that server and database, leaving user name and password empty. Your Windows login is
usually an administrator of LocalDB, so the app warns you: type the name of the database to continue, or create the
read-only login shown on the same screen.

## Test

    dotnet test AIDashboards.slnx

SQL Server tests need a test server and are skipped without one. They create and drop their own databases and logins.

    sqllocaldb create AIDashboardsTest -s

To use another server, set `AIDASH_TEST_SQLSERVER` to its name. Use a throwaway server: the tests need administrator rights.

The PostgreSQL, MySQL and MariaDB tests run against servers on this computer, on ports 55432, 53306 and 53307. They
are skipped unless `AIDASH_TEST_DB_PASSWORD` holds the administrator password. With Docker:

    $env:AIDASH_TEST_DB_PASSWORD = "<a throwaway password>"
    docker run -d --name aidash-test-pg -p 127.0.0.1:55432:5432 -e POSTGRES_PASSWORD=$env:AIDASH_TEST_DB_PASSWORD postgres:17
    docker run -d --name aidash-test-mysql -p 127.0.0.1:53306:3306 -e MYSQL_ROOT_PASSWORD=$env:AIDASH_TEST_DB_PASSWORD mysql:8.4
    docker run -d --name aidash-test-mariadb -p 127.0.0.1:53307:3306 -e MARIADB_ROOT_PASSWORD=$env:AIDASH_TEST_DB_PASSWORD mariadb:11.4

GitHub runs all of these on every push (`.github/workflows/tests.yml`). It sets `AIDASH_TEST_REQUIRE`, so a missing server
fails the tests there instead of skipping them. Package versions are locked in `packages.lock.json`: after changing a
package, build once and commit the changed files.

## Installer

Needs [Inno Setup 6](https://jrsoftware.org/isinfo.php).

    ./installer/build.ps1 -Version 0.1.0

The setup file is written to `artifacts/`. It installs a Windows service named `AIDashboards` that answers only on
http://localhost:5140 and keeps its data in `C:\ProgramData\AIDashboards`. Pass `-SignTool` once there is a certificate.

## Open it to other computers

This needs HTTPS and a certificate. The app does not start with a plain http address that other computers can reach, and
writes the reason to `startup-error.txt` in the data folder. The address and certificate go into `settings.json` in that
folder. **Help** in the app, under "People and sharing", has the steps.

## Backup and moving to another computer

Under **Settings**, then **Backup**, an administrator saves everything as one file, and restores it on this or another
computer. Database passwords and AI keys are not in the file, so type them again after a move. The file does hold card
totals, names and password hashes, so keep it safe. A copy of the data folder itself does not open on another computer.

## Lost administrator password

As an administrator of the computer. It asks for the new password and keeps everything else.

    & "C:\Program Files\AI Dashboards\AIDashboards.Web.exe" reset-password

For a data folder elsewhere, as in development, add `--DataDirectory <full path>`.
