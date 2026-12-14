# AutoCV

Et C#/.NET 10-værktøj, der finder virksomheder, der kan tage en **datatekniker-lærling (programmering)** i Storkøbenhavn og på Sjælland. Det skriver en personlig ansøgning til hver med Claude og sender dem fra din Gmail, men først når du har godkendt dem.

![Review i dashboardet: AI-vurdering, signaler, skræddersyet mail og vedhæftede PDF'er](docs/images/dashboard-review.png)

<table>
<tr>
<td width="50%"><img src="docs/images/eksempel-cv.png" alt="Skræddersyet CV (eksempel)"></td>
<td width="50%"><img src="docs/images/eksempel-ansoegning.png" alt="1-sides ansøgning (eksempel)"></td>
</tr>
<tr>
<td align="center"><sub>Skræddersyet CV: overskrift, profil, projekter og fremhævede kompetencer vælges pr. virksomhed</sub></td>
<td align="center"><sub>1-sides ansøgning med konkrete fakta om virksomheden</sub></td>
</tr>
</table>

<sub>Billederne viser demo-data med den opdigtede elev "Alex Eksempel" og opdigtede virksomheder.</sub>

**Prøv det uden opsætning** (opdigtede data, intet bliver sendt):
```powershell
dotnet run --project src/AutoCV -- demo
```

![Oversigt i dashboardet](docs/images/dashboard-oversigt.png)

## Sådan virker det

```
 FIND                BERIG                 SKRIV (Claude)         DU GODKENDER        SEND             FØLG OP
 lærepladsen.dk  ─▶  hjemmeside, e-mails ─▶ vurderer + skriver  ─▶  i dashboardet  ─▶  Gmail, langsomt ─▶ svar, bounces,
 Jobindex RSS        tegn på C#/.NET        personlig ansøgning     ret, afvis          stop ved fejl      opfølgning, CSV-log
 GitHub-orgs, CVR
 jobagent-mails
 (LinkedIn, The Hub,
 Jobnet), AI-søgning
 egne (CSV)
```

**Hver virksomhed får en skræddersyet pakke:** en kort personlig mail, et **CV i PDF** og en **1-sides ansøgning i PDF**. CV'et har samme design og fakta som altid, men overskrift, profiltekst, rækkefølgen af projekter og de fremhævede kompetencer tilpasses virksomheden. AI'en vælger kun fra `profile/cv.json`, så den kan ikke opfinde projekter. Begge PDF'er kan ses og rettes i dashboardet, før du godkender. `dotnet run --project src/AutoCV -- preview-docs` laver et eksempel i `data/preview/`.

**Hvorfor lærepladsen.dk er førsteprioritet:** I Hovedstaden og Sjælland er **302 virksomheder godkendt** til netop din uddannelse. De har 672 godkendte pladser, men kun 79 lærlinge, og der var **0 åbne opslag** (30.11.2026). De slår altså ikke pladserne op, så uopfordrede ansøgninger er vejen ind. Hele researchen ligger i [`reports/Lærepladssøgning datatekniker Sjælland.md`](reports/).

---

## Opsætning (ca. 15 min)

### 0. Din profil (personlige filer bliver på din computer)
Repoet har eksempel-filer for en opdigtet elev. Kopiér dem og skriv dine egne fakta:
```powershell
Copy-Item profile\profile.example.md    profile\profile.md      # fakta om dig (AI'ens eneste kilde)
Copy-Item profile\cv.example.json       profile\cv.json         # projekter/kompetencer til CV-PDF'en
Copy-Item profile\guidelines.example.md profile\guidelines.md   # skrivestil
```
Læg evt. et rundt foto som `profile/photo-round.png`, sæt `"photo": "profile/photo-round.png"` i `cv.json`, og læg dit faste CV som PDF i roden (fallback). Alle disse filer er i `.gitignore`.

### 1. Claude API-nøgle (til at skrive ansøgninger)
1. Gå til <https://console.anthropic.com> → *API Keys* → *Create key*, og læg et lille beløb på kontoen (fx 100 kr).
2. Gem nøglen som miljøvariabel (PowerShell), og åbn derefter en **ny** terminal:
   ```powershell
   setx ANTHROPIC_API_KEY "sk-ant-..."
   ```
Pris: ca. **0,3 kr. pr. ansøgning** med Claude Opus 5.5 (300 ansøgninger ≈ 100 kr). Ansøgningerne skrives via **Batch API** til halv pris, og svarene kommer efter et par minutter. Vil du hellere have dem med det samme (dobbelt pris), så sæt `"UseBatch": false` under `Claude` i `appsettings.json`. Ved almindelige kald prøver API'et automatisk en anden model, hvis Claude afviser en opgave (server-side fallback). Batch API'et har ikke den funktion, men afvisninger sker næppe ved ansøgninger, og en afvist virksomhed kan bare skrives om.

### 2. Gmail App Password (til at sende)
1. Google-konto → **Sikkerhed** → slå **2-trinsbekræftelse** til.
2. Søg efter **"App-adgangskoder"** → opret en med navnet `AutoCV` → kopiér de 16 tegn.
3. Kopiér `appsettings.Local.example.json` til **`appsettings.Local.json`** og udfyld:
   ```json
   { "AutoCV": { "Mail": {
       "FromAddress": "din.mail@gmail.com",
       "AppPassword": "abcd efgh ijkl mnop",
       "TestRecipient": "din.mail@gmail.com"
   } } }
   ```
   Så længe `TestRecipient` er udfyldt, går **alle mails til dig selv** (med `[TEST → firma]` i emnet). Fjern linjen, når du har set at det ser rigtigt ud.
4. Test: `dotnet run --project src/AutoCV -- test-mail`

`appsettings.Local.json` ligger i `.gitignore` og kommer aldrig på GitHub.

### 3. Jobagenter: LinkedIn, The Hub, Jobnet (anbefalet)
LinkedIn, Jobnet og The Hub må ikke scrapes (vilkår og login), men de sender gerne nye job **på mail**. AutoCV læser **kun** mails fra jobsiderne (linkedin.com, thehub.io, jobnet.dk, jobindex.dk, it-jobbank.dk, graduateland.com, laerepladsen.dk) i din Gmail og trækker arbejdsgiver, by og link ud med Claude. Andre mails bliver aldrig læst.
- **LinkedIn:** søg fx "datatekniker lærling", "elev programmering" og "C# developer" i Region Hovedstaden → slå **Jobsøgningsalarm** til (dagligt, e-mail).
- **The Hub:** opret profil på thehub.io → **Job alerts** (Developer, Copenhagen) → e-mail.
- **Jobnet:** log ind med MitID → **Jobagent** → søgeord "datatekniker", "programmør", "udvikler", område Hovedstaden/Sjælland → e-mail.
- **Jobindex:** en jobagent for "udvikler" i Storkøbenhavn virker også.

**Hvilke opslag findes?** Alle IT-opslag i området, både fra Jobindex/IT-Jobbank og fra jobagent-mails, sorteret efter titlen:

| Slags | Eksempel | Vinkel i ansøgningen |
|---|---|---|
| Elev i programmering | "Elev som datatekniker, programmering" | svarer på opslaget (højest prioritet) |
| Elev i andet speciale | "IT-supporterelev", "Datatekniker-elev, infrastruktur" | søges ikke: du er programmør og skifter ikke speciale |
| IT-job | "IT-supporter", "Junior .NET-udvikler", "Systemadministrator" | søger stillingen, ærlig om at du er elev i 3. år, og nævner restaftale med AUB-refusion |

Senior-, leder-, specialist- og arkitektstillinger springes over, og det samme gælder stillinger, der kræver et universitetsstudie (studentermedhjælper, ph.d., ingeniør). Andre elevopslag (fx salgselev) bliver et signal om, at firmaet uddanner elever. Hvor Jobindex eller IT-Jobbank kun viser en teaser, henter AutoCV selve annoncen bag "Se jobbet".

**Et jobopslag skrives ikke af AutoCV.** Det får sit eget CV og sin egen ansøgning, skrevet i hånden til netop det opslag (med krav, frist og kontaktperson tjekket), og ender derfor på fanen **Opslag** (eller `-- postings`) i stedet for i Review. AutoCV skriver kun de uopfordrede mails. Når du har sendt en ansøgning til et opslag, trykker du **Markér som søgt** (eller `-- applied --id 12`), så firmaet aldrig også får en uopfordret mail. Har et firma uden e-mail eller en styrelse et nyt opslag, kommer det på listen. Har du allerede søgt firmaet, skriver `discover` en ★-linje med opslaget i stedet (én ansøgning pr. firma).

### 4. (Valgfrit) CVR-adgang: flere tusinde IT-firmaer
Gratis, men Erhvervsstyrelsen skal oprette dig. Send en mail til **cvrselvbetjening@erst.dk**:

> Emne: Ansøgning om adgang til CVR system-til-system (Elasticsearch)
>
> Hej. Jeg er datatekniker-elev og vil gerne have adgang til CVR's system-til-system-distribution, så jeg kan finde IT-virksomheder (branchekode 62.10/62.20) i Region Hovedstaden og Sjælland at søge læreplads hos. Kun opslag, ingen videresalg. Venlig hilsen [dit navn], tlf. [dit nummer].

Når du får brugernavn og kodeord, skal de i `appsettings.Local.json` under `"Cvr": { "Username": "...", "Password": "..." }`.

---

## Brug

```powershell
dotnet run --project src/AutoCV          # åbner dashboardet på http://localhost:5080
```

I dashboardet: **1. Find → 2. Berig → 3. Skriv → Review → Godkendt → Send**, og senere **Svar** og **Opfølgning**. Jobopslag ligger på fanen **Opslag**.

Kommandolinje (samme funktioner):

| Kommando | Hvad |
|---|---|
| `-- discover --sources laerepladsen,jobindex,github,jobalerts,manual` | find virksomheder (`ai-search` koster tokens, `--kommuner Ishøj,Greve`) |
| `-- enrich --limit 200` | hent hjemmesider, e-mails og teknologier (gratis) |
| `-- write --limit 20` | Claude skriver ansøgninger → review-køen (`--ids 12,34` skriver kun til bestemte virksomheder) |
| `-- send --max 20` | sender **godkendte** (hverdage 8–16, `--now` for at tvinge) |
| `-- inbox` | finder svar og bounces i din Gmail (hvert autosvar vises kun én gang) |
| `-- webform --id 12 --url https://… [--job]` | søg via virksomhedens webformular. En side til uopfordrede ansøgninger: AutoCV skriver en skræddersyet ansøgning, du uploader PDF'erne og trykker **Markér som søgt**. Med `--job` (et konkret opslag) henter AutoCV opslagets tekst, og firmaet kommer på fanen *Opslag*. Den sendes aldrig på mail. Kan også gøres fra fanen *Virksomheder* |
| `-- reply --file data/replies.json` | svarer virksomhederne i samme tråd, evt. med CV og ansøgning vedhæftet (`attach`), egne filer som fx en engelsk version (`files`) og en kollega på cc (`--dry` viser svarene uden at sende) |
| `-- export` | CSV-log med P-numre til ansøgningsloggen på lærepladsen.dk |
| `-- postings` | jobopslag, der venter på et CV og en ansøgning skrevet i hånden (elevpladser i dit speciale først) |
| `-- applied --id 12 [--how "via opslaget"]` | markér et firma som søgt uden for AutoCV (tæller som sendt, ingen opfølgningsmail) |
| `-- status` | tal |
| `-- backup [--to fil.db]` | sikkerhedskopi af databasen i `data/backups`. AutoCV laver også selv én om dagen og gemmer de nyeste 14. Kopiér aldrig `autocv.db` med en almindelig filkopi: databasen kører i WAL-tilstand, så de nyeste ændringer ligger i `autocv.db-wal`. Gendannelse: stop dashboardet, slet `autocv.db-wal` og `autocv.db-shm`, og kopiér sikkerhedskopien over `autocv.db` |

Egne virksomheder: skriv dem i `data/manual_leads.csv` (`navn;hjemmeside;email;postnr;by`).

## Anbefalet rutine

- **Uge 1:** `DailyLimit` 15–20. Læs **hver** ansøgning, før du godkender. Ret i `profile/guidelines.md`, hvis der er noget, du ikke kan lide, og tryk "Skriv om".
- **Derefter:** skru op til 30–40 om dagen, og godkend i bunker (fx score ≥ 7), men skim stadig.
- **Hver dag:** "Tjek svar". Svar hurtigt på alt, også "nej tak" (tryk "Nej tak → aldrig igen").
- **Efter 7 dage:** fanen *Opfølgning* viser dem uden svar, med telefonnummer. **Ring** til de bedste, og send en kort opfølgning til resten.
- **Hver uge:** `export` → før ansøgningerne ind i ansøgningsloggen på lærepladsen.dk (kræver MitID, så det gør du selv). TEC kan bede om at se den.

## Indbyggede sikkerhedsnet

- **Intet sendes uden din godkendelse.** Testtilstand sender kun til dig selv.
- AI'en må kun bruge fakta fra `profile/profile.md` og virksomhedens egen hjemmeside. Hver tekst tjekkes for opdigtede e-mails, pladsholdere og forkert længde.
- Modtageren skal være en adresse, der står på virksomhedens egen hjemmeside eller hos kilden. Den bliver aldrig gættet, og domænet skal have en mailserver (MX-post) i DNS.
- Højst én ansøgning pr. firma og domæne. Virksomheder, der frabeder sig uopfordrede ansøgninger, springes over.
- Statslige arbejdsgivere (styrelser, ministerier, Forsvaret, politiet, universiteter) må kun ansætte via stillingsopslag, så de får kun svar på opslag, ikke uopfordrede ansøgninger. Det samme gælder kommuner og regioner, som alle har svaret, at de kun ansætter via opslag.
- Langsom afsendelse (1–4 min mellem mails, dagligt loft), og den **stopper ved første fejl**, så Gmail ikke låser kontoen.
- Robots.txt respekteres, og crawleren henter maks. 6 sider pr. hjemmeside med pauser.

**Jura kort:** Spamforbuddet i markedsføringsloven § 10 gælder erhvervsdrivendes markedsføring, ikke en privatpersons jobansøgning (Forbrugerombudsmanden). E-mails til navngivne personer er persondata, så programmet foretrækker job@/info@, gemmer kun det nødvendige og respekterer "nej tak". Det er ikke juridisk rådgivning.

## Projektstruktur

```
profile/profile.md        ← dine fakta (eneste kilde for AI'en) – ret frit
profile/guidelines.md     ← skrivestil baseret på research – ret frit
profile/cv.json           ← CV-fakta (projekter, kompetencer) som CV-PDF’en bygges af
profile/photo-round.png   ← dit foto (trukket ud af dit CV)
src/AutoCV/
  Discovery/              lærepladsen.dk, Jobindex RSS, CVR, AI-websøgning, CSV
  Enrichment/             crawler, e-mail-udtræk, robots.txt, hjemmeside-gæt
  Writing/                Claude-prompt + struktureret JSON-svar + validering
  Documents/              skræddersyet CV + ansøgning som PDF (QuestPDF)
  Sending/                MailKit SMTP/IMAP (afsendelse, svar, bounces)
  Web/ + wwwroot/         dashboard (minimal API + vanilla JS)
  Demo.cs                 demo-data og README-billeder (-- demo, -- readme-images)
tests/AutoCV.Tests/       xUnit (inkl. test mod en falsk Claude-API)
docs/images/              skærmbilleder og eksempel-PDF’er til README
```
