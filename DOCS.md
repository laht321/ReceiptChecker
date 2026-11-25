# ReceiptChecker in Home Assistant

ReceiptChecker is a local Home Assistant app (formerly called an add-on). It analyzes ICA receipt PDFs and keeps monthly spending history in SQLite. Home Assistant supplies login protection through ingress; no app port is exposed on the host.

## Installation on Proxmox

Recommended arrangement: a Home Assistant OS VM on Proxmox. Home Assistant Container/Core does not have the app/add-on store; use the standalone Docker instructions in README.md instead. Do not install Docker directly into Home Assistant OS.

1. Copy `config.yaml`, `Dockerfile`, `.dockerignore`, `DOCS.md` and the complete `ReceiptChecker` source directory into a single local app directory on Home Assistant. The traditional location is `/addons/receiptchecker/`; on newer installations the local apps folder may be named `/local_apps`. Access that folder through the Samba share or an SSH app configured to expose it. Copy source files, not your Windows build output or personal PDFs.
2. In **Settings > Apps** (or **Add-ons**) open the store and select **Check for updates** from the menu. ReceiptChecker should appear under **Local apps/add-ons**.
3. Select **Install**. The first build downloads the .NET SDK/runtime images and NuGet dependencies; internet access is required for installation, not receipt processing.
4. Start ReceiptChecker, enable **Start on boot**, and select **Open Web UI**. Optionally enable **Show in sidebar**.
5. Upload receipts. An October receipt uploaded in November counts toward October, based on the extracted receipt date.

Supported architectures: amd64 (typical Proxmox VM) and aarch64. This package is marked experimental until tested on a real Home Assistant installation.

## Data and backups

The Supervisor provides persistent `/data` storage. The database is `/data/receipts.db`, and antiforgery keys are under `/data/keys`. Restarting or rebuilding the app keeps this data. Include ReceiptChecker in Home Assistant backups. Back up before upgrading or uninstalling; uninstalling may remove the app's data.

To migrate the existing Windows database, stop both applications, copy `%LOCALAPPDATA%\ReceiptChecker\receipts.db`, and place it at `/data/receipts.db` inside this app's private data storage. This is not the Home Assistant `/config` directory and is not normally exposed by Samba. If you do not have administrative access to private app storage, simply re-upload your original PDFs instead. Do not overwrite a database while the app is running.

## Access and privacy

Only Supervisor ingress connections from `172.30.32.2` are accepted. Home Assistant supplies authentication. The sidebar entry is admin-only by default, but there are no separate receipt accounts: anyone authorized to open this app sees the same database. Keep Home Assistant accounts and backups secure.

PDFs are processed locally and not retained. Parsed receipt details are retained until the database is removed. No Home Assistant API token, host networking, privileged access or hardware access is requested.

## Updates and troubleshooting

- After updating source files, use the app's **Rebuild** action and restart. Keep `config.yaml` version in sync with your packaged release.
- If installation fails, inspect the build log. The Home Assistant host needs network access and enough disk space for the .NET build image.
- If ingress reports a bad gateway, check that the app started successfully and inspect its logs. Do not expose the container port to work around ingress authentication.
- For very large uploads, upstream proxies in front of Home Assistant must also allow the request size (up to 51 MB).
- The app still supports only the existing ICA layout. Hosting does not add other store parsers.

The application and ingress behavior can be tested without Home Assistant, but the Docker image and Supervisor installation must also be tested on the target host before relying on it.
