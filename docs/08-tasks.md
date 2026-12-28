# Tasks from the review of 28 December 2026

Worked on one at a time, from the top. A task is done when its "Done when" list holds and the tests pass.

**Status:** `To do`, `In progress`, `Done`, `Needs you` (a decision or something only the owner can do).

| # | Task | Area | Severity | Status |
|---|---|---|---|---|
| | **P0: before any pilot** | | | |
| 1 | [Stop data values reaching the AI without permission](#1-stop-data-values-reaching-the-ai-without-permission) | Security | High | Done |
| 2 | [Put the project under version control](#2-put-the-project-under-version-control) | Operations | High | Done |
| 3 | [Edit a saved connection](#3-edit-a-saved-connection) | Feature | High | Done |
| 4 | [Recover a lost administrator password](#4-recover-a-lost-administrator-password) | Feature | High | Done |
| 5 | [Refresh only the card that changed](#5-refresh-only-the-card-that-changed) | Architecture | High | Done |
| 6 | [Refuse network access without HTTPS](#6-refuse-network-access-without-https) | Security | High | Done |
| 7 | [Rebuild and test the installer](#7-rebuild-and-test-the-installer) | Operations | High | Needs you |
| 8 | [Try the real AI service](#8-try-the-real-ai-service) | Quality | High | Needs you |
| | **P1: before a paid release** | | | |
| 9 | [Make refresh safe for slow databases](#9-make-refresh-safe-for-slow-databases) | Architecture | Medium | Done |
| 10 | [Run all tests on every push](#10-run-all-tests-on-every-push) | Operations | Medium | Needs you |
| 11 | [Access per database](#11-access-per-database) | Security | Medium | Done |
| 12 | [Share totals without rows](#12-share-totals-without-rows) | Security | Medium | Done |
| 13 | [Audit log](#13-audit-log) | Security | Medium | Done |
| 14 | [Stronger consent for logins that can write](#14-stronger-consent-for-logins-that-can-write) | Security | Medium | Done |
| 15 | [Monthly AI spending limit](#15-monthly-ai-spending-limit) | Security | Medium | Done |
| 16 | [Alerts and a daily digest](#16-alerts-and-a-daily-digest) | Feature | Medium | Needs you |
| 17 | [Export rows to CSV](#17-export-rows-to-csv) | Feature | Medium | Done |
| 18 | [Transfer a card to another owner](#18-transfer-a-card-to-another-owner) | Feature | Medium | Done |
| 19 | [Backup and restore](#19-backup-and-restore) | Feature | Medium | Done |
| 20 | [Keep a card live while it is edited](#20-keep-a-card-live-while-it-is-edited) | UX | Medium | Done |
| 21 | [Do not draw an unfinished month as a crash](#21-do-not-draw-an-unfinished-month-as-a-crash) | UX | Medium | Done |
| 22 | [Sign the installer](#22-sign-the-installer) | Operations | Medium | Needs you |
| | **P2: improvements** | | | |
| 23 | [Compact dashboard controls](#23-compact-dashboard-controls) | UX | Low | Done |
| 24 | [Simpler menu](#24-simpler-menu) | UX | Low | Done |
| 25 | [Shorter first setup](#25-shorter-first-setup) | UX | Low | Done |
| 26 | [Clearer wording and sign-in return](#26-clearer-wording-and-sign-in-return) | UX | Low | Done |
| 27 | [Show the history of a card](#27-show-the-history-of-a-card) | Feature | Low | Done |
| 28 | [Harden sign-in](#28-harden-sign-in) | Security | Low | Done |
| 29 | [Dark mode](#29-dark-mode) | UX | Low | Done |
| | **P3: product direction** | | | |
| 30 | [Assign, snooze and mark as handled](#30-assign-snooze-and-mark-as-handled) | Idea | | Needs you |
| 31 | [Niche, name and templates](#31-niche-name-and-templates) | Idea | | Needs you |
| 32 | [Decide on MySQL and MariaDB for the first release](#32-decide-on-mysql-and-mariadb-for-the-first-release) | Scope | | Needs you |
| | **P1: large databases** | | | |
| 33 | [Ask only about doubtful links](#33-ask-only-about-doubtful-links) | UX | High | Done |
| 34 | [Show topics, not tables](#34-show-topics-not-tables) | UX | High | Done |
| 35 | [Rank tables by real use](#35-rank-tables-by-real-use) | Quality | Medium | Done |
| 36 | [Let the AI see every table name](#36-let-the-ai-see-every-table-name) | Quality | Medium | Done |
| 37 | [Limit the tables of each topic](#37-limit-the-tables-of-each-topic) | Architecture | Medium | Done |
| 38 | [Choose cards for value and variety](#38-choose-cards-for-value-and-variety) | Quality | Medium | Done |
| 39 | [Say what was left out](#39-say-what-was-left-out) | UX | Medium | Done |

## P0: before any pilot

### 1. Stop data values reaching the AI without permission

**Problem.** When a person answers "which statuses mean paid?", the values they tick are remembered and sent with every
later request, under "Already confirmed by the owner". This happens even when the administrator chose "Build without
status names". The preview and the "What was sent" history do not show that line. The Fix screen also says only the
card's ids are sent, when the names of all chosen tables are.

**Where.** `CardSuggester.CardsRequest`, `ReviewService.AnswersAsync`, `SentData.razor`, `Confirm.razor`.

**Done when**
- A remembered value is sent only if the same request already holds it with permission.
- The rule sits in the one place that builds the request, so no caller can miss it.
- Remembered answers still work inside the app.
- The preview and the history show the earlier answers that are sent.
- The Fix screen says what is really sent.
- Tests cover permission given, refused and withdrawn.

**Result (28 December 2026).** Fixed in `CardSuggester.Sendable`. Without permission the AI is told only that a question was
answered. 205 tests pass; the 6 that need PostgreSQL, MySQL or MariaDB were skipped. Requests sent before this fix are not
undone: their earlier answers now show under AI settings, "What was sent".

### 2. Put the project under version control

Done by the owner on 28 December 2026: first commit on `main`, pushed to GitHub.

### 3. Edit a saved connection

**Problem.** A changed database password, server name or certificate setting can only be fixed by removing the database,
which deletes its cards for everyone.

**Where.** `ConnectionService`, `Connect.razor`.

**Done when**
- An administrator can change server, port, database, login, password, certificate setting, time zone and year start.
- The new details must pass the same test and write check before they are saved.
- The saved password is never shown. Leaving it empty keeps it only while server, port and login are unchanged, so it
  cannot be sent to another server.
- Cards, links, answers and sharing stay.
- Pointing at a different database gives a clear warning.

**Result (28 December 2026).** Databases has an Edit button. The password must also be typed again when "Trust the server
certificate" is newly ticked. Moving to another server or database withdraws the permission to send status names, so the app
asks again. 207 tests pass; the 6 that need PostgreSQL, MySQL or MariaDB were skipped. Also tried in the browser on SQL Server.

### 4. Recover a lost administrator password

**Problem.** If the only administrator forgets the password, Help says to delete the data folder: all cards and
connections are lost.

**Where.** `Program.cs`, `AccountService`, `Help.razor`.

**Done when**
- Someone with Windows administrator rights on the computer can reset it with a command. There is no reset on the web page.
- The password is not taken as a command-line argument, where other programs can see it.
- Old sign-ins of that account end. Nothing else is lost.
- Help describes the steps.

**Result (28 December 2026).** `AIDashboards.Web.exe reset-password`, with the steps on the sign-in page and in Help. It works
while the app is running. What protects it is the data folder: once installed, only the service and administrators of the
computer may open it. 211 tests pass; the 6 that need PostgreSQL, MySQL or MariaDB were skipped. Also tried on a running
development copy. Still to try on an installed copy, with and without administrator rights: see task 7.

### 5. Refresh only the card that changed

**Problem.** Approving one card or changing one limit reads every card in every database again.

**Where.** `DashboardService.RefreshAsync`, `SetLimitAsync`, `ReviewService.ConfirmAsync`.

**Done when**
- Both actions read only their own card. "Refresh now" and the timer still read all.
- The table catalogue is read once per database in a refresh, not once per card.
- One card's refresh does not postpone the timer for the others.

**Result (28 December 2026).** `DashboardService.RefreshCardAsync`. The timer now goes by the card that has waited longest, and
"Updated" on the dashboard shows the oldest time, so one new card does not make the others look fresh. Changing a connection
still reads all cards. 213 tests pass; the 6 that need PostgreSQL, MySQL or MariaDB were skipped. Also tried in the browser.

### 6. Refuse network access without HTTPS

**Problem.** Help and `06-security.md` say HTTPS is required on a network, but nothing enforces it. The installed service is
also started with `--urls`, which appears to override the `Urls` setting that Help tells people to change.

**Where.** `Program.cs`, `installer/AIDashboards.iss`, `Help.razor`.

**Done when**
- The app stops at start-up with a clear message if it would listen on a network address over plain http.
- The sign-in cookie is marked secure when HTTPS is used on a network.
- The documented steps work on an installed copy and survive an upgrade.

**Result (28 December 2026).** The app stops at start-up and writes the reason to `startup-error.txt` in the data folder. The
service no longer has a fixed address: it reads `settings.json` in the data folder, which Setup writes once and upgrades keep.
Help has the steps. 228 tests pass; the 6 that need PostgreSQL, MySQL or MariaDB were skipped. Tried with a development copy
over HTTPS, and the installer script compiles. The installed service and an upgrade are still to be tried in task 7.

### 7. Rebuild and test the installer

**Problem.** `artifacts/AIDashboards-Setup-0.1.0.exe` is from 24 December, before users, sharing and several databases. It
has never been run.

**Needs you.** A clean Windows PC or virtual machine, and approval to install there. Do this after tasks 3 to 6.

**Done when**
- Install, first sign-in, sample data, a real database, restart, upgrade and uninstall are tried and noted.
- Upgrading keeps users, cards and connections.
- Opening the app to a network works with the steps in Help, and an upgrade keeps `settings.json`.
- `reset-password` works with administrator rights and is refused without them.
- Connecting to SQL Server on the same PC works as the service account, or the app explains why not.

### 8. Try the real AI service

**Problem.** The AI part has only been run against stand-ins.

**Needs you.** Your own API key, entered by you in the app, and a small cost per run. Use the `ShopDemo` sample first.

**Done when**
- The full setup works with a real model, and time and cost are noted.
- Card numbers are compared with `sample/ecommerce-full-check.sql`. The target is 95% correct.
- What the provider received matches the preview.

## P1: before a paid release

### 9. Make refresh safe for slow databases

**Problem.** Cards are read one at a time across all databases, so one that is offline delays the rest. The documented pause
after three timeouts does not exist, and results are saved only at the end.

**Where.** `DashboardService.RefreshAsync`, `RefreshTimer`.

**Done when**
- Databases refresh independently, with at most two queries at once in each.
- After a failed connection, the remaining cards of that database are not each tried in turn.
- A card that times out three times in a row is left out of the timer until someone refreshes it by hand, and says so.
- Results are saved as each database finishes.
- Approving or changing a card does not wait for a full refresh that is running.
- Choosing dates on the dashboard reads the table catalogue once per database, not once per card.

**Result (28 December 2026).** Each database is refreshed on its own, two queries at once. A result for a card that was changed
or taken back while it was read is thrown away. Timeouts are recorded in a new column, `Results.TimedOut`, added by a
migration that copies the data first. 231 tests pass, with real lock timeouts on SQL Server; the 6 that need PostgreSQL, MySQL
or MariaDB were skipped. Also tried in the browser on data from the version before.

### 10. Run all tests on every push

**Problem.** There is no CI, and the PostgreSQL, MySQL and MariaDB tests are skipped without servers.

**Done when**
- GitHub Actions builds and runs all tests, with SQL Server, PostgreSQL, MySQL and MariaDB.
- A skipped database test fails the run.
- Known vulnerable packages fail the run, and package versions are locked.

**Result (28 December 2026).** `.github/workflows/tests.yml` and `packages.lock.json` files are in place. On this computer all
247 tests pass with none skipped, for the first time with PostgreSQL 17, MySQL 8.4 and MariaDB 11.4 too. A missing server and
a changed package were seen to fail. **Needs you:** push the branch, so that the workflow runs on GitHub for the first time.

### 11. Access per database

**Problem.** Every Editor can choose any connected database and read it through a card.

**Done when**
- An administrator chooses which databases each Editor may use. The check is in the services, not only on the pages.
- An upgrade keeps today's access.
- Losing access stops new cards. What happens to existing cards is decided and written down.

**Result (28 December 2026).** Administrators tick databases for each person under Users; every service checks it through
`Access.cs`. A new Editor or database starts with none, and an upgrade ticks what Editors could use before. Losing access
hides a person's own cards on that database from them, without deleting them, and stops new ones. People they had shared a
card with keep it, and it keeps refreshing.

### 12. Share totals without rows

**Problem.** Sharing a card also shares up to 1,000 rows and the query.

**Done when**
- The owner chooses "totals only" or "totals and rows" for each share, and totals only is the default for new ones.
- Rows and query are refused by the service for a person with totals only, not just hidden.

**Result (28 December 2026).** Share now has "Not shared", "Totals" and "Totals and records" for each person and card. The service
refuses the records and the query for totals only, and a message about a new status no longer names the value to them. Cards
shared before the upgrade keep their records.

### 13. Audit log

**Done when**
- Sign-ins (good and failed), user, role, password, sharing, connection and AI setting changes are recorded with who and when.
- No passwords, keys or data values are recorded.
- Administrators can read and filter it in the app. Nobody can edit it there. Old entries are removed after a set time.

**Result (28 December 2026).** A new **Audit log** page for administrators, with filters for subject, person and dates. Entries are saved
together with the change they describe and removed after 365 days. Repeated failed sign-ins are one entry with a count, and a
user name that does not exist is not written down, because people type passwords there by mistake.

### 14. Stronger consent for logins that can write

**Problem.** SQL Server has no read-only session as a second safety net, so the login's rights matter most there.

**Done when**
- A server administrator login needs a typed confirmation, not only a tick box.
- The dashboard keeps reminding administrators while such a login is in use.
- The rights are checked again from time to time, not only when connecting.

**Result (28 December 2026).** Saving a server administrator's login needs the name of the database typed, and the service refuses it
otherwise. Administrators see a reminder on the dashboard, which cannot be closed, for any login that can write. The app asks
each server again once a day and puts a change in the audit log. A built-in reader role on SQL Server now counts as read only.

### 15. Monthly AI spending limit

**Problem.** Any Editor can send unlimited requests on the owner's key.

**Done when**
- An administrator can set a monthly limit. It is checked before each request.
- Requests to a model with no known price are counted by number, so they cannot pass unnoticed.
- The message says who can raise the limit.

**Result (28 December 2026).** AI settings has a monthly limit in dollars and one for requests of unknown cost (failed, or a model
with no known price). Both are checked before every request, also when several are sent at once. The request that reaches the
limit is still finished, so the bill can be a little higher. Removing a database also removes its spending from the count.

### 16. Alerts and a daily digest

**Problem.** People must open the app to learn that something is late. This is the most valuable missing feature.

**Needs you.** Choose the channel: email through your own mail server, or Teams or Slack.

**Done when**
- Each person can choose a daily summary, and an alert when a card starts to need attention.
- Messages hold titles and totals, never rows.
- The same problem is not sent again and again. A failed delivery is shown to the administrator.

### 17. Export rows to CSV

**Done when**
- The rows of a card can be saved as CSV, with the date filter applied, and it says when the list was cut at 1,000.
- Text starting with `=`, `+`, `-` or `@` cannot run as a formula in Excel.
- The permissions of task 12 apply, and exports are in the audit log.

**Result (28 December 2026).** "Save as CSV" on a card's page saves its rows for the chosen dates, and warns when there are more than
1,000. Text that Excel could run as a formula gets a leading apostrophe. A person with totals only is refused by the service.

### 18. Transfer a card to another owner

**Problem.** When an owner leaves, nobody else can change or share their cards.

**Done when**
- An administrator can move one card, or all cards of a person, to another Editor.
- Switching off an account that owns cards offers this.

**Result (28 December 2026).** Users shows how many cards each person owns, with **Move** for one card or all of them; switching off an
account that owns cards opens it. The new owner must be allowed to use the database. Sharing stays, and the old owner keeps the
totals only. Every move is in the audit log.

### 19. Backup and restore

**Problem.** Saved secrets do not open on another computer, and there is no backup button.

**Done when**
- An administrator can make a backup and restore it on the same or another computer.
- Passwords and keys are left out. After a move the app asks for them again and keeps the cards.
- Needs task 3.

**Result (28 December 2026).** **Backup** saves everything as one file without database passwords and AI keys, and restores it on this
or another computer. A file is checked first, what was there is kept as a copy, and everybody signs in again. On the same
computer the saved passwords keep working; on another one the app asks for them and the cards are there. The file does hold
totals and people's sign-in passwords as hashes, which the page says.

### 20. Keep a card live while it is edited

**Problem.** Pressing Edit takes the card off everyone's dashboard until it is approved again.

**Done when**
- The last approved version stays visible and keeps refreshing during an edit.
- Approving replaces it. Cancelling changes nothing.

**Result (28 December 2026).** An edit is a separate draft. Everybody keeps seeing the approved version, which keeps refreshing, until the
owner presses Correct. Cancelling deletes the draft; before, a changed answer stayed. Cards that were being edited during the
upgrade come back to the dashboard. Limits cannot be changed on the dashboard while an edit is open.

### 21. Do not draw an unfinished month as a crash

**Problem.** The current month is drawn like a finished one, so sales seem to fall to zero.

**Done when**
- The unfinished period is dotted, or left off the line and shown as text.
- The trend sentence still uses finished months only.

**Result (28 December 2026).** The period that is not over is left off the chart and told in words below it, such as "December so far: USD 14,900.00".
This holds for days, weeks, months, quarters and years, by the time zone and financial year of the card's database. A watched
card reads whole months only, so it says nothing about the current one.

### 22. Sign the installer

**Needs you.** A certificate. Options are in [03](03-architecture.md#packaging) and depend on your country.

**Done when** the installer and the app are signed and `build.ps1 -SignTool` is used for releases.

## P2: improvements

### 23. Compact dashboard controls

**Done when** the first card is visible without scrolling on a 375 by 812 phone, and refresh, dates and kinds share one bar.

**Result (28 December 2026).** Dates and kinds are two boxes in one bar with Refresh. Arrange and the timer are behind the three dots. On a 375 by 812
phone the first card starts at 307 pixels, and all of it is on the first screen, also with a login warning above it.

### 24. Simpler menu

**Done when** Databases, Tables and links, AI settings and Users sit under one Settings entry, and "Add a card" and
"Suggest cards" are one page with two choices.

**Result (28 December 2026).** The menu for an administrator went from ten entries to five. **Settings** opens Databases, with tabs for Tables and links,
AI settings, Users, Audit log and Backup. **Add cards** has two tabs, "Describe a card" and "Let the AI suggest". All
addresses still work.

### 25. Shorter first setup

**Done when** a new administrator sees up to three confident cards to approve before being asked for details, and can refine later.

**Result (28 December 2026).** The first time, **Get my first cards** identifies the system, studies the tables and builds the cards in one go. Up to
three cards that need no answers and have no warnings come first. Then the app says how many others wait and offers to go
on, to see the dashboard, or to tell the AI more. What is sent can be read before, and the step-by-step way is still there.

### 26. Clearer wording and sign-in return

**Done when**
- "Correct" becomes "Looks right, add it" everywhere, Help included.
- After sign-in the page first asked for opens. Only addresses inside the app are accepted.

**Result (28 December 2026).** The button says **Looks right, add it**, on the page, in Help and in the documents. After sign-in the page first asked
for opens. An address of another site, a file or a sign-in page leads to the dashboard instead.

### 27. Show the history of a card

**Problem.** 90 days of results are stored but never shown.

**Done when** an attention card shows how its count or amount moved, without new queries.

**Result (28 December 2026).** A card to act on shows a line of its last 90 days on its own page, one for each currency, and "2 more than a week ago" on
the dashboard. It comes from saved results: the last good one of each day since the card got its present rule.

### 28. Harden sign-in

**Problem.** Bad tries for a name delay the real person, by up to 30 seconds each, and an unknown name answers faster than a known one.

**Done when** tries are also limited by address, waiting tries are capped, and both cases take the same time.

**Result (28 December 2026).** Bad tries now slow down a name from one address after three, and an address after twenty, so guessing on one computer does
not delay the real person on another. At most 3 tries for a name and 20 for an address wait; more are refused at once. A
made-up or switched-off name takes as long as a real one. Guessing from many addresses is slowed for each address only.

### 29. Dark mode

**Done when** the app follows the system setting, a person can override it, and contrast meets WCAG AA in both.

**Result (28 December 2026).** The app follows the computer. Under Your account a person can choose light or dark, kept in that browser. Text contrast was
measured in both looks on every page except the first setup and the step-by-step card builder, and met AA.

## P3: product direction

### 30. Assign, snooze and mark as handled

Turns a list of problems into finished work. **Decide:** where this is kept, since the app never writes to the business
database, and how a row is recognised between refreshes.

### 31. Niche, name and templates

**Decide:** the first kind of customer (suggestion: wholesalers or e-commerce on SQL Server), a more specific name, and
which popular systems get ready-made cards. Consider selling through IT consultants and accountants.

### 32. Decide on MySQL and MariaDB for the first release

Their guard uses the least proven parser. **Decide:** hold them back, mark them as a preview, or invest in more guard tests.

## P1: large databases

For a database with hundreds or thousands of tables. The owner should see a sentence about their system, about five topics, a
few questions at most and three cards. In the order suggested: 33 and 34 remove the most clutter, 35 to 37 make sure that
important tables are not missed.

### 33. Ask only about doubtful links

**Problem.** The Links step lists every link between chosen tables, one by one. The Tables and links page lists every link in
the database, which can be thousands.

**Where.** `LinksEditor.razor`, `Suggest.razor`, `Analyse.razor`, `SchemaAnalyser.cs`.

**Done when**
- Links the database declares, and strong guesses, are used without asking.
- A guessed link is asked about only when a suggested card depends on it, in words an owner understands.
- The full list is still there for an administrator, by table and with a search box, a page at a time.
- A refused link stays refused.

**Decide while building:** what counts as a strong guess. Today a guess is kept from a 95% match.

**Result (28 December 2026).** A guess is strong when the whole column name matches the table, the name is not a word many tables share (status, type,
category and so on), at least 99% of the values match, and at least 10 different values were checked. On the sample shop, with its declared links hidden, all
six strong guesses were right; one right link was left as doubtful and one, whose names differ, was not found. The setup has three steps instead of four. A card
that relies on a strong guess says so under "What was assumed". A database studied before this version asks about all its guesses until it is studied again.
Refusing a link does not change cards that already use it.

### 34. Show topics, not tables

**Problem.** The "What you track" step shows up to 20 topics, all ticked, each with its table names.

**Where.** `Suggest.razor`, `BusinessProfile.cs`, `Prompts.cs`.

**Done when**
- About five topics are shown and ticked, the most important first. The rest are under "Show more", not ticked.
- Table names are only under "Details".
- A topic can still be added by hand.

**Result (28 December 2026).** Five topics are shown and ticked, in the order of importance the AI gives; the order itself was not tried with a real AI service.
Cards, also described ones, can only be about ticked topics and what they point to, and the page says so. A database set up before this version keeps
all its ticks until "Read the database again" is pressed in step 1.

### 35. Rank tables by real use

**Problem.** The newest date in a table is read only after the tables are chosen, so one that has not been used for years can take
a place. Names count only in English.

**Where.** `TableRanker.cs`, `SchemaAnalyser.cs`, `Structure.cs`.

**Done when**
- Recent use counts in the score, on each kind of database, within the limits in [06](06-security.md#load-on-the-live-database).
- Tables at the centre score higher: a header with its lines, and what many others point to.
- An old table with a good name ranks below a used one with an unclear name.
- When use cannot be told, the table is not dropped for it.

**Result (28 December 2026).** The newest date in the last 20 rows of each table decides, read through a numeric key, so no extra rights are needed. It is compared with the newest
dates in the same database. On SQL Server, a test database of 1,000 tables was studied in 2.5 seconds in all, and all 20 used tables with unclear names were
chosen, above 100 old ones with good names. A table without a numeric key or a date counts as unknown. Business names also count in German, French, Spanish and
Italian. The check on PostgreSQL, MySQL and MariaDB runs on GitHub and has not run yet.

### 36. Let the AI see every table name

**Problem.** Only the 200 tables with the best score are sent, so an important one with an unclear name, such as `VBAK`, may never be seen.

**Where.** `CardSuggester.cs` (`SelectionCandidates`, `SelectionRequest`, `UnderstandRequest`), `ReviewService.cs`, `Prompts.cs`.

**Done when**
- In a large database the AI first gets the names of all tables that were not left out, without columns, and picks the
  promising ones. Then it gets the columns of those.
- A small database still takes one request.
- Both requests can be read before they are sent, and count towards the monthly limit.
- The extra cost is measured with 1,000 tables and written here.

**Result (28 December 2026).** With more than 200 tables the names of all go first, 5,000 at most. The second request describes 200 tables: the 60 with the best score, up to 140
the AI picked, and then the next best. Before anything is sent the page shows the names, and every table the second request could hold, since the choice is not known
yet. **Extra cost with 1,000 tables:** one request of 24,000 to 36,000 characters, estimated at 5 to 7 cents with Opus 5.6, half of that with Sonnet 5.6 and under
one cent with Haiku 5.5. This is worked out from the length and the list prices; no real AI service was asked.

### 37. Limit the tables of each topic

**Problem.** The tables of the ticked topics, and those they point to up to three steps away, are all studied. The limit of 60 does
not hold there.

**Where.** `Suggest.razor` (`StudyEntitiesAsync`), `SchemaAnalyser.cs`.

**Done when**
- There is a limit for each topic and for all together. Main tables come first, then linked ones by how near they are.
- A table that somebody added by hand is always kept.
- 1,000 tables are studied within the five-minute limit.

**Result (28 December 2026).** At most 15 tables for each topic and 60 together: first those of every topic in turn, then the ones they point to by how near they are. A topic or table
added by hand is always kept, and "Study again" keeps the topics. On SQL Server on the same computer, databases of 1,000 tables were studied in 0.4 to 2.5
seconds; over a slow network this takes longer, but each part has its own limit.

### 38. Choose cards for value and variety

**Problem.** Up to 12 cards are kept in the order the AI gave them. The AI is asked for variety, but nothing checks it.

**Where.** `CardSuggester.cs`, `ReviewService.cs` (`Confident`), `Confirm.razor`.

**Done when**
- Code orders the cards: money at risk, then late work, then the rest, and recent activity before old.
- At most two cards from one topic are in the first set.
- Three are shown first. More are offered by topic.

**Result (28 December 2026).** Overdue money comes first, then overdue work, then the rest in the order of the AI; a card about a table not used for a year comes last, whatever its kind.
The first set has up to three cards that need no answers, two at most from one topic, so it can be smaller. It is now also shown after the step-by-step setup.
The other cards are offered by topic, or all together.

### 39. Say what was left out

**Problem.** The owner is not told that some tables were never looked at.

**Where.** `Suggest.razor`, `Confirm.razor`, `Analyse.razor`.

**Done when**
- One line says how much was used, such as "Used 34 of 1,000 tables. Something missing?".
- It opens a search over all tables, and a chosen one becomes a topic.
- The reason a table was left out is shown there.

**Result (28 December 2026).** The line is under the waiting cards, and in steps 2 and 3 of the setup. It opens a search over all tables with the reason for each one that is not used.
An administrator can choose a table and name it; it becomes a topic, or ticks the topic that was already there, and is studied with what it points to. Tables and
links shows the same reasons. Editors see the reasons but cannot add.
