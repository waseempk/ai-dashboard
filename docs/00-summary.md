# AI Dashboards: summary

**Stage 1 (documents). No code is written until you reply "APPROVED".** Facts checked on 24 December 2026.

**Promise:** "Connect your database and see what needs attention today."

## Documents

| File | Contents |
|---|---|
| [01-product.md](01-product.md) | Users, scope, user stories, success measures |
| [02-screens.md](02-screens.md) | Screens, wireframes, empty, loading and error states |
| [03-architecture.md](03-architecture.md) | Components, technology choices, key decisions |
| [04-ai-design.md](04-ai-design.md) | Analysis, prompts, validation, confidence, cost |
| [05-data-model.md](05-data-model.md) | App tables, card definition, examples, hard data problems |
| [06-security.md](06-security.md) | Read-only, query checks, secrets, privacy, login scripts |
| [07-build-plan.md](07-build-plan.md) | Milestones and tests |

Your request stopped at "06-security.md:". I wrote 06 from your rules. I added 07 because Stage 2 needs a plan. If you had more items, send them.

## Main decisions

| Topic | Decision |
|---|---|
| How AI creates cards | AI fills a structured card definition. Our code writes the SQL and the plain-language rule. |
| Platform | .NET 10 (LTS), Blazor Web App with Interactive Server, MudBlazor |
| Charts | MudBlazor's built-in charts. Apache ECharts if they are not enough. |
| App storage | SQLite with EF Core |
| Database access | Vendor drivers, Dapper, our own catalog queries |
| SQL check | ScriptDom (SQL Server), pgsqlparser (PostgreSQL), SqlParserCS (MySQL, MariaDB, SQLite) |
| AI provider | Claude behind our own interface. Default model `claude-opus-5-6`. |
| Install | Signed Windows installer (Inno Setup). Runs as a Windows service. Opens in the browser. |
| Access | One app password |

## Main risks

| Risk | Effect | What we do |
|---|---|---|
| A card is wrong but looks right | The owner acts on a false number | Every card is confirmed by the user. The rule text comes from the same definition as the SQL. Unclear means ask or leave out. |
| The card definition cannot express some rule | Some cards cannot be built | The app says so. Track these requests and extend the definition. |
| Real databases are messier than the sample | Few good suggestions | Test on several messy databases from milestone 2 |
| The MySQL parser is not the server's own parser | A check could be bypassed | We write the SQL ourselves, allow a small set of syntax only, and require a read-only login |
| Users connect with an admin login | Writes become possible if our checks fail | Warn clearly, give scripts, require an explicit "continue anyway" |
| Windows shows a warning for a new signed app | Non-experts stop at install | Sign from the first release. Reputation builds over time. |
| Code signing has country limits | The cheapest option may not be open to you | See [03](03-architecture.md#packaging) |

## What I need you to approve

1. The AI fills a card definition. It never writes SQL.
2. The technology table above.
3. Claude as the only AI provider in the basic version. Others fit the interface later.
4. `claude-opus-5-6` as the default model. It costs about $0.16 to $0.38 to analyse one database. `claude-sonnet-5-6` costs about half. `claude-haiku-5-5` costs about a cent ([04](04-ai-design.md#cost)).
5. An app password, even on your own machine.
6. Windows installer first. Linux and Docker are later.
7. "Try with sample data" works without an API key, using ready-made cards.
8. Basic version does no currency conversion. Totals are shown per currency.
9. Supported servers: SQL Server 2019+, PostgreSQL 15+, MySQL 8.4 and 9.7, MariaDB 10.11, 11.4, 11.8 and 12.3.

## Questions for you

- Which country will you sign the installer from, and as a person or a company?
- Will you sell the product or give it away? This affects the Inno Setup licence request.
- Do you have one or two real databases (with copies or permission) for testing?
