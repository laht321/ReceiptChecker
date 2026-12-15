# Kvittokollen i Home Assistant

Kvittokollen är en lokal Home Assistant-app som analyserar ICA-kvitton i PDF-format och sparar månadshistorik i SQLite. Home Assistant skyddar appen med sin inloggning via ingress; ingen app-port exponeras på värden.

## Installation på Proxmox

Rekommenderad lösning är en virtuell maskin med Home Assistant OS på Proxmox. Home Assistant Container/Core har ingen appbutik; följ i stället Docker-anvisningarna i README.md. Installera inte Docker direkt i Home Assistant OS.

1. Kopiera `config.yaml`, `Dockerfile`, `.dockerignore`, `DOCS.md` och hela källkodskatalogen `ReceiptChecker` till en lokal appkatalog i Home Assistant. Den traditionella sökvägen är `/addons/receiptchecker/`; i nyare installationer kan katalogen för lokala appar heta `/local_apps`. Öppna den via Samba-resursen eller en SSH-app som har åtkomst till katalogen. Kopiera källfiler, inte Windows-byggfiler eller privata PDF-kvitton.
2. Öppna appbutiken under **Inställningar > Appar** (eller **Tillägg**) och välj **Sök efter uppdateringar** i menyn. Kvittokollen bör visas under **Lokala appar/tillägg**.
3. Välj **Installera**. Den första byggningen hämtar .NET SDK-/runtime-avbildningar och NuGet-paket; internet behövs för installationen, inte för att behandla kvitton.
4. Starta Kvittokollen, aktivera **Starta vid uppstart** och välj **Öppna webbgränssnitt**. Du kan även aktivera **Visa i sidomenyn**.
5. Ladda upp kvitton. Granska datumförslaget för varje kvitto och bekräfta eller rätta det mot originalet. Bara bekräftade datum räknas i månadssummorna.

Arkitekturer som stöds: amd64 (vanligt i Proxmox-VM) och aarch64. Paketet är markerat som experimentellt tills det har testats i en riktig Home Assistant-installation.

## Data och säkerhetskopior

Supervisor tillhandahåller beständig lagring i `/data`. Databasen ligger i `/data/receipts.db` och antiförfalskningsnycklarna i `/data/keys`. Data finns kvar när appen startas om eller byggs om. Ta med Kvittokollen i Home Assistants säkerhetskopior. Säkerhetskopiera före uppgradering eller avinstallation; avinstallation kan ta bort appens data.

För att flytta den befintliga Windows-databasen stoppar du båda programmen, kopierar `%LOCALAPPDATA%\ReceiptChecker\receipts.db` och placerar den som `/data/receipts.db` i appens privata datalagring. Det är inte Home Assistants `/config`-katalog och den exponeras normalt inte via Samba. Om du saknar administratörsåtkomst till appens privata lagring kan du i stället ladda upp originalkvittona igen. Ersätt aldrig en databas medan appen körs.

## Åtkomst och integritet

Endast Supervisor-anslutningar via ingress från `172.30.32.2` godtas. Home Assistant sköter inloggningen. Sidomenyn är som standard begränsad till administratörer, men det finns inga separata kvittokonton: alla som får öppna appen ser samma databas. Skydda Home Assistant-konton och säkerhetskopior.

PDF-filer behandlas lokalt och sparas inte. Tolkade kvittouppgifter sparas tills databasen tas bort. Appen begär varken Home Assistant API-token, värdsnätverk, privilegierad åtkomst eller hårdvaruåtkomst.

## Uppdatering och felsökning

- När du har uppdaterat källfilerna använder du appens åtgärd **Bygg om** och startar om. Håll versionen i `config.yaml` synkroniserad med den paketerade utgåvan.
- Efter uppdatering till datumgranskningen visas tidigare sparade kvitton som ogranskade. Granska datumen i appen; de börjar räknas i månadssummorna när du bekräftat eller rättat dem.
- Om installationen misslyckas granskar du byggloggen. Home Assistant-värden behöver nätverksåtkomst och tillräckligt med diskutrymme för .NET-byggavbildningen.
- Om ingress visar ett fel om otillgänglig server kontrollerar du att appen startat och granskar loggarna. Exponera inte containerporten för att kringgå ingressinloggningen.
- För mycket stora uppladdningar måste även eventuella proxyservrar framför Home Assistant tillåta förfrågningar på upp till 51 MB.
- Appen stöder fortfarande bara det befintliga ICA-formatet. Driftmiljön lägger inte till stöd för andra butiker.

Appen och ingressfunktionen kan testas utan Home Assistant, men Docker-avbildningen och Supervisor-installationen måste också provas på målservern innan du förlitar dig på dem.
