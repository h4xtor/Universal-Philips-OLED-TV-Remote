# Overlevering til Haxi — 15. december 2026

EJERENS DOM (15.12): Designet og farven er godkendt af ejeren h4xtor — sort/mørkegrå STUEKONTROL, guld-accent, grøn online/rød offline beholdes. Kravet nu: stabilitet, det skal virke 100 %. TV-guiden skal være mere up to date, og fyldhuller i appen skal udfyldes.

STAND NU (verificeret 15.12):
Windows: PR #2 head 864eff4, kladde, ingen merge. 203/203 tests. Styring-layout uden scroll verificeret ved 1440x900, 1280x720 og 1080x720. EXE'er bygget (71,8 MB self-contained / 510 kB lille). Ejeren har testet mod rigtigt TV: discovery fandt TV'et, parring lykkedes. Nyt layout/design endnu ikke bekræftet på hans skærm.
Android: Stuekontrol.apk 4.0.1 bygget lokalt (66 kB, 33/33 kerne-tests, lokalt signeret). Koden er committet lokalt (10a9aa8), men KAN IKKE pushes gennem broen, fordi broen kun tager tekstfiler under windows/. APK 4.0.0 kunne ikke forbinde til TV'et hos ejeren; 4.0.1 rettede fire forbindelsesfejl (SSDP ikke bundet til wifi, subnet-scan kunne ramme mobildata, uverificeret kandidat kasseret, fejl slugt tavst) og tilføjede diagnoselog. 4.0.1 er endnu ikke bekræftet testet mod TV'et.

BEDES ÅBNET I BROEN: android/ (så Android-koden kan komme i repoet), windows/.gitignore og PLAN.md, som stadig afvises.

OPGAVER:
a) STABILITET 100 %: Gennemgå forbindelsesvejen ende-til-ende i begge apps: discovery, parring, genforbindelse efter standby/netværksskift. Alt, der kan fejle tavst, skal melde konkret årsag på dansk. Ingen funktion kaldes færdig, før den er bevist mod rigtigt TV eller markeret uverificeret.
b) TV-GUIDE UP TO DATE: Friske data altid — automatisk EPG-opdatering (EPGShare01 DK1) ved opstart og med fornuftigt interval, cache-alder vist til brugeren, nu/næste korrekt mod klokken, huller i programdata håndteret ærligt uden opfundne programmer. Begge apps.
c) FYLDHULLER: Find og list konkret halvt færdige funktioner, manglende tilstande (tom guide, ingen kanaler, TV i standby), manglende feedback ved tryk og forskelle mellem Windows/Android, så begge kan det samme. Luk dem derefter.
d) UVERIFICERET skal bevises eller markeres: tænd fra standby, Wake-on-LAN, Ambilight-svarform, ccid-tuning, HDMI-valg, ADB-godkendelse/installation (Windows), Android-forbindelse mod rigtigt TV.

RAMMER: Ingen merge (ejerens egen handling). Design/farver beholdes. Alt UI på dansk. Ingen scroll på Styring. Ærlige testtal, evidens pr. påstand.
