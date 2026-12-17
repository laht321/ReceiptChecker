# AGENTS.md

Instructions for AI coding agents (Claude Code, GitHub Copilot and others) working in this repository.

## Start of every session

1. Read [TODO.md](TODO.md). It is the shared backlog and triage list for the two maintainers. Check **Pågår** so you don't redo work in progress, and pick up work from **Nästa** unless asked otherwise.
2. When you finish something from the list, move it to **Klart** with today's date in the same change. Add new ideas, bugs or tech debt you discover to **Inkorg** or **Kända problem** instead of fixing unrelated things on the side.

## What this is

Kvittokollen (ReceiptChecker): an ASP.NET Core 8 Razor Pages app that parses ICA grocery receipts (PDFs from Kivra) into categorised spending. It is self-hosted, single user per install: one maintainer runs it with Docker on Unraid, the other as a Home Assistant app (ingress). There are no user accounts; each install has its own SQLite database.

## Commands

```powershell
dotnet build
dotnet test
dotnet run --project .\ReceiptChecker\ReceiptChecker.csproj --launch-profile http   # http://localhost:5042
```

Set `ReceiptDatabasePath` (config or `--ReceiptDatabasePath=...`) to use a throwaway database when testing against real data.

## Architecture

- `ReceiptChecker/Services/ReceiptParser.cs` – reads PDF text with PdfPig, parses items, deposits, discounts and totals, and holds the built-in category keyword rules. Saved receipts are re-categorised on every load (`RefreshSaved`), so rule changes apply without re-importing.
- `ReceiptChecker/Services/ReceiptStore.cs` – SQLite storage. Receipts are stored as JSON keyed by an id (`PdfHash`: SHA-256 of the PDF for uploads, `KIVRA-{key}` for Kivra imports). User category choices live in their own tables. Schema changes are additive migrations in `InitializeAsync`.
- `ReceiptChecker/Services/Kivra*.cs` – experimental Kivra import via Kivra's undocumented web API: BankID login (`KivraLoginService`), receipt list and PDF download (`KivraReceiptPreviewClient`), import with date gate, key-based de-duplication and rate-limit handling (`KivraImporter`).
- `ReceiptChecker/Pages/` – `Index` (overview, upload, categories, date review), `Kivra` (import), `Data` (clear saved data), `Privacy`.
- `ReceiptChecker/Services/HomeAssistantIngressMiddleware.cs` – path base handling for Home Assistant ingress. Build every URL with `Url.Content`/`Url.Page` so it works behind ingress.

## Conventions

- UI text, README, code comments and TODO.md are in **Swedish**; identifiers are in English. Category names are English internally and translated in `SwedishText`.
- Keep the default keyword rules in code; user choices belong in the database (see the design note in `ReceiptParser`).
- No external services: receipts are never sent anywhere except to Kivra itself during import. Don't add analytics, AI calls or third-party APIs.
- Don't log receipt contents, file names or credentials; log failure types only.
- Never delete user data automatically; destructive actions need explicit confirmation in the UI.
- Add or update tests in `ReceiptChecker.Tests` for behaviour changes. Page tests run a real Kestrel host and cover both plain and ingress paths.
- Update README.md (Swedish) and the privacy page when behaviour or stored data changes.

## Git

Work on a feature branch and fast-forward `main` when the change is done. Push only when the maintainer asks. Don't commit `.claude/` (local preview config).
