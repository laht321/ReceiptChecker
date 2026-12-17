# Kvittokollen

En ASP.NET Core 8-applikation med Razor Pages som hjälper dig att förstå matutgifterna utifrån ICA-kvitton i PDF-format från Kivra.

## Kör programmet

Installera .NET 8 SDK eller en kompatibel senare version:

```powershell
dotnet run --project .\ReceiptChecker\ReceiptChecker.csproj --launch-profile https
```

Öppna localhost-adressen som programmet skriver ut. Välj en eller flera PDF-filer och klicka på **Analysera kvitton**. Tolkade uppgifter sparas mellan besöken. Filtrera översikten, kategorierna, produkterna, kvittodetaljerna och exporten med månadslistan eller en månadslänk.

## Funktioner

- Tar emot 1–100 PDF-filer per uppladdning, högst 10 MB per fil och 50 MB totalt (servern kan ha en lägre gräns).
- Läser produkter, artikelnummer, tryckta mängder, radbelopp, separata rabatter och pant.
- Visar tolkade utgifter, betalda kvittosummor, rabatter, genomsnitt per kvitto, uppskattade kategorier, produktlistor och kvittodetaljer i kronor.
- Visar ett kompakt linjediagram över månadsutgifter från sparade kvittodatum. Håll markören över eller fokusera en punkt för att se beloppet; klicka för att byta till månadens sammanställning utan att ladda om sidan. Diagrammet visar hela historiken och markerar den valda månaden. Negativa summor visas under noll; streckade linjer markerar månader som saknar data, inte månader med noll kronor. Exakta summor och antal kvitton finns under diagrammet. Det fungerar utan JavaScript och kan rullas i sidled på små skärmar.
- Visar ett kompakt ringdiagram med färgförklaringar, belopp och avrundade procentsatser per kategori. Klicka på en kategori för att visa eller dölja den (andelarna räknas om), klicka på en tårtbit för att fokusera på en kategori eller använd **Visa alla** / **Dölj alla**. Produktlistan filtreras på motsvarande sätt. Andelarna beräknas av positiva kategorisummor inklusive pant; rabatter och kategorier med noll eller negativ summa visas under diagrammet. Diagrammet visas utan JavaScript (filtrering kräver JavaScript) och använder inga externa diagramtjänster.
- Laddar ner en sammanställd JSON-rapport för kategorigranskning. Klicka på **Ladda ner JSON-rapport** efter analysen, granska filen och bifoga den sedan i en chatt. Rapporten innehåller alla tolkade varor, med **Övrigt / granska** först, artikelnummer, mängder per enhet, antal kvitton, belopp, kategorier och summeringar. Rabatter och pant hålls åtskilda. Rapporten räknar misslyckade importer och kvittovarningar, men innehåller inte varningstexterna.
- Rapporten innehåller inte kvittofilnamn, butiksnamn, datum eller betalningsuppgifter, men produktnamn och belopp kan ändå vara känsliga. Nedladdningen kräver JavaScript, sparas lokalt och skickas inte automatiskt till någon annan.
- Öppna **Dina inköp** för att se produktlistan och ändra en produkts kategori; listan är hopfälld från början. Artikelnummer som lästs från kvittona visas under produktnamnet. Om flera kvittorader med samma namn har olika nummer visas alla, och saknade nummer markeras. Med JavaScript sparas kategorivalet utan sidomladdning, med en bekräftelse och bibehållet filter i ringdiagrammet; utan JavaScript används knappen **Spara**. Valet sparas i databasen för det tryckta produktnamnet och för de artikelnummer som produkten har på dina sparade kvitton, ersätter nyckelordsreglerna och gäller alla sparade och framtida kvitton. Tack vare artikelnumret följer valet med när ICA trycker namnet på ett annat sätt (till exempel förkortat); ett val för artikelnumret går före ett val för namnet. Rader utan artikelnummer använder namnvalet. Välj **Återställ automatisk kategori** för att ta bort valet för namnet och dess artikelnummer.
- Sparar tolkade uppgifter i en lokal SQLite-databas och hoppar över identiska PDF-filer för att undvika dubbelräkning; meddelandet efter uppladdningen visar vilka filer som hoppades över. Olika PDF-filer för samma köp tas inte bort automatiskt, men flaggas som möjliga dubbletter (se nedan).
- Ber dig granska bara osäkra datum: när inget giltigt datum hittas eller när kvittot innehåller flera olika datumkandidater. Ett entydigt datum från tolken används direkt. Du kan bekräfta, rätta eller markera ett osäkert datum som okänt; det ursprungligen tolkade datumet behålls separat. Tidigare sparade kvitton fortsätter använda sina befintliga datum. Står ett klockslag direkt efter kvittots enda datum (till exempel `2026-11-27 22:40`) sparas det som inköpstid.
- Flaggar troliga dubbletter: kvitton från samma butik med samma datum och betalda belopp. Om båda kvittona har klockslag måste de ligga inom två minuter från varandra. Välj **Möjliga dubbletter** i periodlistan för att granska dem. Under **Visa kvittodetaljer** kan du ta bort ett enskilt kvitto efter att ha kryssat i en bekräftelse; borttagningen kan inte ångras och dina kategorival påverkas inte.
- Jämför tolkade belopp med den tryckta betalsumman och visar olästa rader, saknade summor och avvikelser. En summa som stämmer verifierar bara beräkningen, inte tolkningen av produkter eller kategorier.
- Hanterar fel för varje fil separat så att giltiga kvitton i samma uppladdning ändå kan analyseras.

## Experimentell Kivra-import

Under **Lägg till kvitton** finns länken **Hämta kvitton från Kivra**. Logga in med BankID genom att skanna QR-koden på en annan enhet eller öppna BankID på samma telefon, och återvänd vid behov manuellt till Kvittokollen. Välj sedan ett startdatum och klicka på **Importera kvitton**.

- Importen hämtar ICA-kvitton (även apotek med ICA i namnet) från och med startdatumet. Kopior och kvitton i papperskorgen utesluts. Kivras kvittolista är sorterad med nyast först, så hämtningen avbryts när den passerat startdatumet.
- Första gången föreslås ett år bakåt. Därefter föreslås 30 dagar före det senast importerade Kivra-kvittot, eftersom kvitton kan dyka upp i Kivra efter köpet. Du kan välja ett annat datum.
- Varje kvitto sparas med sin Kivra-nyckel. Kvitton som redan är importerade hoppas över utan att PDF-filen hämtas igen. Kivra skapar en ny PDF-fil vid varje hämtning, så PDF-kontrollsumman kan inte användas för att känna igen dem.
- Datum och klockslag hämtas från Kivra och omvandlas till svensk tid; de behöver inte granskas. Varorna läses ur kvittots PDF-fil med samma tolk som vid uppladdning.
- PDF-filerna hämtas 15 åt gången med en kort paus mellan varje fil; sidan fortsätter automatiskt tills alla är klara och visar sedan hur många som importerades, redan fanns eller inte kunde läsas. Kivra tillåter bara ett tiotal snabba hämtningar i följd. När Kivra säger stopp väntar importen och försöker igen, så en större import kan ta några minuter.
- **Förhandsvisa kvittolistan** visar listan utan att importera något.

Funktionen kräver JavaScript och en betrodd installation.

**Kvitton som laddats upp manuellt** saknar Kivra-nyckel och känns inte igen av importen; samma köp skulle då räknas två gånger. Om du tidigare laddat upp Kivra-kvitton manuellt: öppna **Sparad data**, välj **Uppladdade kvitton** (dina kategorival behålls om du inte kryssar i rutan för dem) och importera sedan från Kivra. Appen tar aldrig bort data automatiskt.

Importen använder Kivras odokumenterade webbgränssnitt som kan ändras eller omfattas av villkor. En sessionskaka binder inloggningen till webbläsaren. BankID ska godkännas inom tre minuter; därefter gäller inloggningen i 15 minuter efter senaste användning, men högst två timmar. Inloggningsuppgifter lagras endast i serverminnet och kastas vid avslut, avbrott eller när inloggningen löpt ut. QR-koder genereras lokalt. Dela aldrig QR-koden eller BankID-länken och godkänn bara en inloggning som du själv har startat.

## Kvittoformat och begränsningar

Tolken har verifierats mot ett tvåsidigt Kivra-kvitto från Maxi ICA Stormarknad Sundsvall med rubrikerna `Beskrivning Artikelnummer Pris Mängd Summa(SEK)`, en totalsumma märkt `Betalat`, separata rabattrader och en pantrad. Den läser inbäddad PDF-text med PdfPig och bygger upp rader från deras koordinater. Den använder inte OCR, extern AI eller externa kvittotjänster. Skannade kvitton, krypterade PDF-filer och andra tabellformat kan avvisas eller kräva mer stöd.

Tryckta radbelopp är avgörande: pris per enhet multiplicerat med mängden kan skilja sig från kvittots radbelopp. Rabatter ligger kvar som en separat negativ kategori i stället för att fördelas på enskilda varor. Produkter grupperas när deras tryckta namn är identiska. Kategorierna omfattar vanliga svenska matvaror samt hushålls-, hygien- och barnprodukter; en pantrad direkt efter en okänd vara med motsvarande mängd kan identifiera den som en dryck. Nyckelord matchas utan hänsyn till versaler och gemener och oftast som delsträngar. `ost` och `ris` måste stå i början av ett ord, medan `max`, `vin`, `öl` och `te` måste vara hela ord för att undvika oavsiktliga träffar. Om flera nyckelord matchar vinner det längsta; vid lika längd används kategorin som står först i `ReceiptParser.cs`. Kategorireglerna tillämpas på nytt när sparade kvitton läses in, så ändringar uppdaterar även tidigare importerade kvitton utan att den lagrade datan skrivs om. Pantrader markerade med `*` (till exempel `*Pant 2,00 4 8,00`) läses som pant; äldre sparade kvitton kan återställa sådana rader från sina varningar. Kategorierna är uppskattningar och varor som inte känns igen eller är svårtolkade hamnar under **Övrigt / granska**.

## Integritet

Uppladdade kvitton behandlas på programservern och skickas inte till tredjepartstjänster. Tolkade kvitton (inklusive filnamn, butik, datum, inköp, belopp och varningar), PDF-kontrollsummor och dina kategorival (produktnamn, artikelnummer och kategorier) sparas i SQLite; originalfilerna sparas inte. Ramverket kan tillfälligt lagra uppladdningar på disk medan en begäran behandlas. Felloggar innehåller feltyper, inte filnamn eller kvittoinnehåll. Resultatsidan använder cacheinställningen `no-store`. Läs mer på programmets integritetssida.

Som standard ligger databasen i `%LOCALAPPDATA%\ReceiptChecker\receipts.db` på Windows (serverns lokala programdatamapp). Den befintliga sökvägen behålls för att kunna fortsätta använda sparade kvitton efter namnbytet. Bekräftade och rättade kvittodatum sparas tillsammans med kvittouppgifterna. Ange `ReceiptDatabasePath` i konfigurationen eller som miljövariabel för att använda en annan absolut sökväg. Säkerhetskopiera databasen när programmet är stoppat. Under **Sparad data** i menyn kan du ta bort uppladdade kvitton, kvitton från Kivra eller alla kvitton, och valfritt även dina kategorival. Borttagningen kräver att du skriver `RADERA`, kan inte ångras och komprimerar databasfilen efteråt så att uppgifterna inte ligger kvar i filen. Du kan också ta bort all sparad data genom att stoppa programmet och radera databasen samt eventuella SQLite-journalfiler bredvid den. Skydda säkerhetskopior eftersom de innehåller privata inköpsuppgifter.

Kör programmet på en betrodd lokal dator för personligt bruk. Det finns inga användarkonton eller åtkomstkontroller, och programmet är inte avsett att exponeras offentligt utan ytterligare skydd.

## Kör på Proxmox / Home Assistant

**Rekommenderat:** kör Home Assistant OS i en Proxmox-VM och installera Kvittokollen som en lokal app. Den öppnas i Home Assistant, använder Home Assistants inloggning och sparar databasen i appens beständiga `/data`-katalog. Se [installationsanvisningarna för Home Assistant](DOCS.md). Home Assistant Container/Core har ingen appbutik; använd Docker i stället.

### Fristående Docker

Använd en Linux-VM med Docker Engine och Compose-plugin på Proxmox eller en befintlig Docker-värd. En VM är enklare än nästlad Docker i en LXC. Installera inte detta direkt på Proxmox-värden eller inuti Home Assistant OS.

Kopiera källkoden och containerfilerna till Docker-värden och kör följande kommandon från projektets rot:

```sh
docker compose up -d --build
docker compose logs -f receiptchecker
```

Standardporten är bunden **endast till localhost** (`127.0.0.1:8099`) eftersom den fristående appen saknar inloggning. Använd en autentiserad HTTPS-proxy på samma värd eller en SSH-tunnel från din dator:

```sh
ssh -L 8099:127.0.0.1:8099 ditt-användarnamn@din-docker-värd
```

Öppna sedan `http://localhost:8099`. Exponera inte port 8099 offentligt. En fristående installation skyddas inte av Home Assistant bara för att den körs på samma Proxmox-server.

SQLite-databasen och antiförfalskningsnycklarna sparas i Compose-volymen `receiptchecker-data` under `/data`. Det äldre volymnamnet behålls för befintliga installationer. `docker compose down` behåller volymen; **`docker compose down -v` tar bort den**. Om du redan har en databas stoppar du appen och kopierar `receipts.db` till volymen innan du startar igen, eller laddar upp PDF-filerna på nytt. Säkerhetskopiera volymen när appen är stoppad.

Uppdatera genom att kopiera den nya källkoden och köra `docker compose up -d --build` igen. Containeravbildningarna använder .NET 8 för Debian; amd64 och aarch64 stöds. Containern kräver varken privilegierad åtkomst eller autentiseringsuppgifter för Home Assistant API.

### Konfiguration för drift

- `ReceiptDatabasePath`: databasens sökväg; containrar använder `/data/receipts.db`.
- `DataProtectionPath`: katalog för beständiga antiförfalskningsnycklar; containrar använder `/data/keys`. Nycklarna krypteras inte i vila; skydda volymen och säkerhetskopiorna.
- `HttpsRedirectionEnabled`: standardvärdet är `true`; containrar anger `false` eftersom Home Assistant eller en extern proxy hanterar TLS.
- `HomeAssistantIngress`: standardvärdet är `false`; Home Assistant-paketet anger `true`, accepterar endast Supervisor på `172.30.32.2` och använder `X-Ingress-Path` för korrekta adresser till resurser, länkar och formulär. Aktivera inte detta för fristående Docker.

Home Assistant-paketet är experimentellt tills containerbygget och installationen har verifierats på din server. Lokal kompilering och test av ingress ersätter inte provning på målservern.

## Bygg

```powershell
dotnet build .\ReceiptChecker\ReceiptChecker.csproj
```

Exempel på privata kvitton ingår inte i projektet.
