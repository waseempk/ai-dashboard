# Build plan (Stage 2)

Rough planning estimates for one developer at 30 hours a week. They are judgement, not measurement. Each milestone ends with something you can run.

| # | Milestone | Weeks | Done when |
|---|---|---|---|
| 1 | Skeleton, app password, sample SQLite data, ready-made cards, dashboard | 2 | "Try with sample data" works. Chart choice confirmed. |
| 2 | Card definition, compiler and guard for SQL Server and SQLite, login script and write check | 3 | Example cards give the same numbers as hand-written SQL |
| 3 | Connect, catalog reading, table ranking, inferred links, progress | 2 | Works on a 500-table test database within limits |
| 4 | Claude provider, prompts, validation, confidence, confirm and fix screens | 3 | A real database gives confirmed cards. Token cost measured. |
| 5 | PostgreSQL, then MySQL and MariaDB | 2.5 | Same tests pass on all |
| 6 | Add more, plain-English cards, refresh timer, change detection, empty and error states | 2 | All user stories pass |
| 7 | Installer, signing, upgrade, help pages, pilot | 1.5 | A non-expert installs it without help |

Total: about 16 weeks. Start the signing identity check in milestone 1, because it can take days.

If time runs short, release with SQL Server and PostgreSQL first and add MySQL after.

## Tests

| Test | What it proves |
|---|---|
| Guard attack set (writes, stacked statements, comments, odd syntax) | Every one is rejected, per dialect |
| Compiler results against hand-written SQL | Numbers are right, per dialect |
| Data traps: part payments, two currencies, cancelled rows, duplicates, empty values, month and time zone edges | Hard cases are handled |
| Messy databases: no foreign keys, `tblTrx01` names, status codes, 500 tables | Suggestions and questions are sensible |
| Hostile names that read like instructions | The AI output stays valid and harmless |
| AI failures with a fake provider | Each failure shows the right screen |
| Secret scan of logs and the app database | No plain secrets |
| Read-only proof: server audit or log during a full test run | Only `SELECT` statements arrive |

Accuracy tests run again whenever the prompt or the default model changes.
