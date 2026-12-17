# Backlogg

Gemensam backlogg och triage för Kvittokollen. Agenter (Claude, Copilot m.fl.) läser den här filen i början av varje session, se [AGENTS.md](AGENTS.md).

**Så använder vi den**

- Nya idéer och buggar läggs under **Inkorg** med en rad och gärna vem som föreslog den.
- Vid triage flyttas punkter till **Nästa** (prioriterad ordning), **Idéer** (kanske senare) eller stryks.
- Den som börjar på något flyttar punkten till **Pågår** och anger gren eller namn.
- När något är klart flyttas det till **Klart** med datum. Ta bort gamla rader under Klart när listan blir lång; git-historiken finns kvar.

## Inkorg

- Importera hushållets onlineköp som skickas med e-post (samma PDF-format som Kivra). Första importen görs manuellt via Thunderbird → spara bilagor → ladda upp. Löpande: spara och ladda upp nya kvitton då och då.

## Pågår

- (inget just nu)

## Nästa

1. Prisutveckling per produkt: artikelnummer och styckpris/kilopris över tid, lista över största prisökningar.
2. Visa källa (Kivra eller uppladdning) på varje kvitto i listan.
3. Sök och sortering i tabellen **Dina inköp**.

## Idéer

- Jämför priser för samma artikel mellan butiker.
- Kategoritrender per månad (staplat diagram, förändring mot föregående månad).
- Rabattinsikter: sparad andel, varor som oftast köps på erbjudande, vilken butik som ger mest rabatt.
- Månadsbudget per kategori med varning vid överskridande.
- Köprytm per vara ("köps var 9:e dag, senast för 12 dagar sedan").
- Pantsaldo (betald mot returnerad pant); oklart om returer syns på kvittona.
- CSV-export bredvid JSON-rapporten.
- Markera två misstänkta dubbletter som "inte dubbletter" (behövs bara för äldre kvitton utan klockslag).

## Kända problem och teknisk skuld

- Kivra-inloggningens livslängd (15 min efter senaste användning, högst 2 h) saknar test; kräver en klocka som kan bytas ut i tester.
- Fler regressionstester för tolken med anonymiserade rader (`*Pant 2,00 4 8,00`, nyckelordsfall som Hallon/Cola & hallon, Färskost/färs).
- Klockslag ur PDF är inte verifierat mot ett riktigt ICA-kvitto: tolken läser bara `ÅÅÅÅ-MM-DD HH:MM` på samma rad. Kontrollera med en uppladdad PDF och justera mönstret i `ReceiptParser` om tiden står någon annanstans.
- Helautomatisk Kivra-synk går inte: varje import kräver en ny BankID-inloggning. Avsiktligt.

## Klart

- 2026-12-17 – Läsa inköpstid ur PDF-filen när klockslaget står direkt efter datumet (se Kända problem).
- 2026-12-17 – Kategorival per artikelnummer, så att ett val gäller alla förkortade varianter av ett produktnamn.
- 2026-12-17 – Ta bort enskilda kvitton och flagga troliga dubbletter.
- 2026-12-17 – Sidan **Sparad data** för att ta bort uppladdade kvitton, Kivra-kvitton eller allt.
- 2026-12-17 – Import av kvitton från Kivra med datumgräns och Kivra-nyckel som dubblettskydd.
- 2026-12-15 – Experimentell Kivra-förhandsvisning.
