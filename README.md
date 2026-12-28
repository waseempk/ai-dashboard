# AI Dashboards

Connect a business database and see what needs attention today.
The design is in [docs/](docs/00-summary.md).

## Status

Milestones 1 to 7 of [the build plan](docs/07-build-plan.md) are built, with these gaps:

- The AI part has only been run against stand-ins, never the real service.
- The installer has been built but never run, so the Windows service, its account and upgrading an installed copy
  are untested.
- The installer is not signed. That needs a certificate.
- No pilot with real users yet.

Works with SQL Server, PostgreSQL, MySQL and MariaDB. Tested with LocalDB, PostgreSQL 17, MySQL 8.4 and MariaDB 11.4.

Card suggestions need your own Claude or OpenAI API key, entered under **AI settings** in the app. Requests are billed
by the provider.

The app upgrades its own database at start-up. After changing `AppDbContext`, add a migration:

    dotnet tool restore
    dotnet ef migrations add <Name> --project src/AIDashboards.Data

Before it changes the database it copies it to `app.db.before-upgrade-<time>` in the same folder. The last five are kept.

## Run

Needs the .NET 10 SDK.

    dotnet run --project src/AIDashboards.Web --launch-profile http

Open http://localhost:5141, choose a password, then "Try with sample data".
In development, data is kept in `.data/`. Delete that folder to start again.

## Sample shop database

`sample/ecommerce.sql` creates a SQL Server database named `ShopDemo`: customers, products, orders, shipments and
invoices, with dates relative to the day you run it. It stops if `ShopDemo` already exists.

    sqlcmd -S "(localdb)\MSSQLLocalDB" -E -b -i sample/ecommerce.sql

At the end it prints what a correct dashboard should show that day, so you can check your cards against it. In the app,
connect to that server and database, leaving user name and password empty. Your Windows login can change data, so the
app warns you; tick the box to continue, or create the read-only login shown on the same screen.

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

## Lost administrator password

As an administrator of the computer. It asks for the new password and keeps everything else.

    & "C:\Program Files\AI Dashboards\AIDashboards.Web.exe" reset-password

For a data folder elsewhere, as in development, add `--DataDirectory <full path>`.
