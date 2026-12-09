# ReceiptChecker

An ASP.NET Core 8 Razor Pages application for understanding supermarket spending from ICA receipt PDFs downloaded from Kivra.

## Run

With the .NET 8 SDK or a compatible later SDK installed:

```powershell
dotnet run --project .\ReceiptChecker\ReceiptChecker.csproj --launch-profile https
```

Open the localhost URL printed by the application. Select one or multiple PDFs and choose **Analyze receipts**. Parsed results are saved between visits. Use the monthly selector or a month link to filter the overview, categories, products, receipt details and export.

## Features

- Accepts 1–100 PDFs per batch, up to 10 MB per PDF and 50 MB total (hosting servers may impose a lower request limit).
- Extracts products, article numbers, printed quantities, final line amounts, separate discounts and deposits.
- Shows extracted spending, receipt payments, discounts, average receipt, estimated categories, product rankings and receipt details in SEK.
- Shows a compact monthly spending line chart from saved receipt dates. Hover or focus a point to see its amount; click to open that month's breakdown. The graph retains the complete history and highlights the selected month. Negative totals fall below zero; dashed lines indicate gaps with missing months, not zero spending. Exact totals and receipt counts are available below the graph. It works without JavaScript and scrolls horizontally on small screens.
- Shows a compact category donut chart with a color-matched legend, amounts and rounded percentages. Click legend entries to hide or show categories (shares recalculate), click a slice to focus on one category, or use **Show all** / **Hide all**. The product list is filtered to match. Shares use positive category totals, including deposits; discounts and zero/negative categories are listed below the chart instead. The chart renders without JavaScript (filtering requires it) and uses no external chart services.
- Downloads an aggregated JSON results report for category review. Select **Download JSON report** after analyzing, review the file, then attach it in chat. The report lists all extracted items, with `Other / review` items first, article numbers, per-unit quantities, receipt counts, spending, categories and summary totals. Discounts and deposits remain separate. It includes counts of import failures and receipt warnings, but not their text.
- The report excludes receipt filenames, store names, dates and payment details; purchase names and spending are still sensitive. Downloading requires JavaScript, saves a local file, and does not send anything to a third party automatically.
- Lets you change a product's category from the product list. The choice is saved in the database for that exact printed product name, overrides the keyword rules, and applies to all saved and future receipts. Choose **Reset to automatic** to remove it. Differently printed names (for example truncated variants) need their own choice.
- Saves parsed results in a local SQLite database and skips byte-identical PDFs across uploads to avoid double-counting. Different PDFs representing the same purchase are not automatically detected.
- Groups spending by the date extracted from each receipt, not the upload date. The parser takes the first valid `yyyy-MM-dd` date it finds, which is not guaranteed to be the purchase date; check it against the original. Receipts with unknown dates remain in all-time results and can be reviewed separately; they are not included in monthly totals.
- Compares extracted amounts against the printed payment total and surfaces unread rows, missing totals and discrepancies. A matching total verifies arithmetic only, not product interpretation or categories.
- Handles failed files individually so valid receipts in the same batch can still be analyzed.

## Supported layout and limitations

The parser was verified against a two-page Maxi ICA Stormarknad Sundsvall Kivra receipt with the headings `Beskrivning Artikelnummer Pris Mängd Summa(SEK)`, a `Betalat` total, separate discount lines and a `Pant` deposit line. It reads embedded PDF text using PdfPig and reconstructs rows from their coordinates. It does not use OCR, an external AI service, or external receipt-processing APIs. Scanned receipts, encrypted PDFs and other table layouts may be rejected or need additional support.

Final printed line amounts are authoritative: multiplying the displayed unit price and quantity can differ from the actual receipt line amount. Discounts remain a separate negative category rather than being guessed onto individual products. Product grouping uses identical printed names. Categories cover common Swedish grocery, household, personal-care, and baby-product terms; an immediately following bottle-deposit line with a matching quantity can identify an otherwise unclear drink. Keyword matching is case-insensitive and generally matches substrings; `ost` and `ris` must start a word, while `max`, `vin`, `öl` and `te` must be whole words to prevent accidental matches inside other words. When multiple keywords match, the longest wins; equally long matches use the category listed first in `ReceiptParser.cs`. Category rules are re-applied whenever saved receipts are loaded, so changing them also updates previously imported receipts; the stored data itself is not rewritten. Deposit rows marked with `*` (such as `*Pant 2,00 4 8,00`) are read as deposits; receipts saved before this was supported recover them from their stored warnings when loaded. Category matches are still estimates, and unsupported or ambiguous products remain **Other / review**.

## Privacy

Uploaded receipts are processed on the application server, not sent to third-party services. Parsed receipts (including filenames, store, date, purchases, amounts and warnings), PDF hashes and your category choices (product names and categories) are stored in SQLite; original PDFs are not stored. The framework may temporarily buffer multipart uploads on disk until the request ends. Error logging records failure types, not filenames or receipt contents. The results page requests `no-store` caching. See the in-app Privacy page for details.

By default, the database is `%LOCALAPPDATA%\ReceiptChecker\receipts.db` on Windows (the application server's local application data directory). Set `ReceiptDatabasePath` via configuration or the environment to use a different absolute path. Back up the database while the application is stopped. To remove all saved data, stop the application and delete the database and any SQLite journal files alongside it; there is currently no in-app deletion. Protect backups as they contain personal purchase information.

Run on a trusted local machine for personal use. There are no user accounts or access controls, and the application is not intended for public hosting without additional deployment controls.

## Host on Proxmox / Home Assistant

**Recommended:** run Home Assistant OS in a Proxmox VM and install ReceiptChecker as a local app/add-on. It opens inside Home Assistant, uses Home Assistant's login, and keeps the database in the app's persistent `/data` directory. See [Home Assistant installation instructions](DOCS.md). Home Assistant Container/Core has no add-on store; use Docker instead.

### Standalone Docker

Use a Linux VM with Docker Engine and the Compose plugin on Proxmox, or an existing Docker host. A VM is simpler than nested Docker in an LXC. Do not install this directly on the Proxmox host or inside Home Assistant OS.

Copy the source and container files to your Docker host, then run from the project root:

```sh
docker compose up -d --build
docker compose logs -f receiptchecker
```

The default port binding is **localhost only** (`127.0.0.1:8099`) because the standalone app has no login. Use an authenticated HTTPS reverse proxy on the same host, or an SSH tunnel from your computer:

```sh
ssh -L 8099:127.0.0.1:8099 your-user@your-docker-host
```

Then open `http://localhost:8099`. Do not expose port 8099 publicly. A standalone deployment is not protected by Home Assistant merely because it runs on the same Proxmox server.

SQLite and antiforgery keys are stored in the named `receiptchecker-data` volume at `/data`. `docker compose down` retains it; **`docker compose down -v` deletes it**. For an existing database, stop the app and copy `receipts.db` into that volume before starting again, or re-upload your PDFs. Back up the volume with the app stopped.

To update, copy the new source and run `docker compose up -d --build` again. Container images use .NET 8 Debian runtime/SDK images; amd64 and aarch64 are supported. The container does not require privileged access or Home Assistant API credentials.

### Hosting configuration

- `ReceiptDatabasePath`: database file location; containers use `/data/receipts.db`.
- `DataProtectionPath`: persistent antiforgery key directory; containers use `/data/keys`. These keys are not encrypted at rest; protect the volume and backups.
- `HttpsRedirectionEnabled`: defaults to `true`; containers set `false` because TLS is handled by Home Assistant or your external proxy.
- `HomeAssistantIngress`: defaults to `false`; the Home Assistant package sets `true`, accepts only the Supervisor at `172.30.32.2`, and uses `X-Ingress-Path` for correct asset URLs, links and forms. Do not enable it for standalone Docker.

The Home Assistant package is experimental until its container build and installation are verified on your server. Source builds and local ingress checks do not replace a test on the target host.

## Build

```powershell
dotnet build .\ReceiptChecker\ReceiptChecker.csproj
```

Personal receipt samples are not included in the repository.
