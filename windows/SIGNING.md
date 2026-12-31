# Signing Haul for Windows

Researched in December 2026 for one person in India who publishes Haul on GitHub. Nothing was bought or signed up for.
Prices change: look at the linked page before paying.

## Recommendation

1. **Decide on a licence first.** The repository is public but has no licence. The two cheapest routes are for open-source
   projects, and SignPath requires an OSI-approved licence. Which one is the owner's decision.
2. **Then buy Certum Open Source Code Signing in the cloud (€49).** Ask Certum before paying whether they accept a person
   in India and whether Haul's own project page is enough; neither is written on their pages.
3. **Or apply to SignPath Foundation (free).** They may refuse, Windows shows *their* name as publisher, and they sign
   other people's files, such as yt-dlp's, only under narrow conditions.
4. **Without an open-source licence:** SSL.com IV ($129 a year plus key storage) or Certum Standard in the cloud (from €209).
5. **Don't pay for EV**, and don't count on Azure Artifact Signing (individuals: US and Canada only) or the Microsoft
   Store (a YouTube downloader is likely to conflict with its policies).

Whichever it is: sign **every** unsigned program file, not only the installer, with a timestamp. That should satisfy Smart
App Control. SmartScreen will still warn about the first downloads, but shows a verified name instead of "unknown publisher".

Until then the honest advice to users is: normal downloads work, and Haul says which helper Windows blocked
(Settings › Video). Haul must not work around Smart App Control or tell people to switch it off.

## How Windows decides

**Smart App Control** (Windows 11) looks at each program file and each DLL when it is loaded [1][2][3]:

1. Microsoft's cloud service predicts whether the file is safe. Known good: it runs. Malicious or unwanted: blocked.
2. No confident prediction: it runs only with a valid signature from a certificate authority in Microsoft's Trusted Root
   Program. Unsigned or badly signed: blocked.

So a normal certificate counts from the first day, without a reputation. RSA and ECC certificates are both accepted [2].
A self-signed certificate doesn't count. The message the owner saw is what Windows shows when a program runs but a file it
loads is blocked; "Learn more" or Protection history names the file [4].

| State | What it does |
|---|---|
| Evaluation | Watches whether the PC suits it, blocks nothing, and turns itself off if it would be in the way too often [1] |
| On | Blocks as above |
| Off | Does nothing. It used to need a clean Windows installation to turn on again; since 2026 it can be turned on in Windows Security where available [3][5]. An October 2026 update (KB5127648) was reported to stop some people from doing that [6] |

**SmartScreen** is separate: it checks a *downloaded* file when it is first opened. It wants reputation, for the file or
for the publisher's certificate. OV, IV and EV certificates all warn until that has built up; Microsoft says there is no exact
threshold and that it can take weeks and hundreds of installations. EV no longer skips this. Without a signature every new version starts
from zero; with the same certificate the reputation can carry over [7].

## Options

| | Person in India? | Price | Where the key is | Smart App Control right away? | SmartScreen at first | Remarks |
|---|---|---|---|---|---|---|
| **Certum Open Source**, cloud [8][9] | Probably; not stated | €49 | Certum's cloud (SimplySign) | Yes* | Warns | Needs proof of identity, a utility bill in the person's name and a public open-source project linked to them. 5,000 signatures a month |
| **SignPath Foundation** [10] | No country limit found | Free | SignPath | Yes*, for what they agree to sign | Warns | OSI licence for all components, project already released, manual approval of each release, multi-factor login, "Code signing policy" on the project page. Publisher shown: SignPath Foundation |
| **Certum Standard**, cloud [9][11] | Probably; not stated | from €209 | Certum's cloud | Yes* | Warns | Proof of identity and a utility bill; no open-source project needed |
| **SSL.com IV** [12] | Not confirmed | $129 a year, less for longer terms | YubiKey (+$379) or eSigner cloud (about $20 a month, from a search result) | Yes* | Warns | The certificate names the person |
| **Sectigo, DigiCert** OV [13] | Not checked | about $700 a year | Token or cloud | Yes* | Warns | No advantage for Haul over the ones above |
| **EV**, any seller [7][13] | Usually for companies | about $350–970 a year | Token or cloud | Yes*, no better than OV | Warns | Its old SmartScreen advantage is gone |
| **Azure Artifact Signing** [14][15] | **No**: individuals only in the US and Canada; India isn't among the countries for organisations either | from $9.99 a month | Microsoft's cloud | Yes* | Warns | Microsoft's own suggestion; worth checking again later |
| **Microsoft Store, MSIX** [7][16] | Registration for individuals is free; India not checked separately | Free | Microsoft signs again | Yes* | No warning | See "Store" below |
| **Microsoft Store, EXE installer** [17] | As above | Free, plus a certificate | The seller's | Yes*, through that certificate | Not checked | The installer and its files must already be signed: saves nothing |

\* According to Microsoft's description. Not tried with Haul on a PC with Smart App Control.

Rules for all sellers: a code-signing certificate issued since 1 March 2026 lasts at most 460 days [18] (Certum: 459 [11]), so
"3 years" means reissuing in between. Since June 2023 the key must be in certified hardware or a cloud service, never in a file; for
GitHub Actions a cloud key is the practical one. A timestamp keeps signed files valid after the certificate ends.

**Store.** The Store policies (version 7.20, in force since 22 October 2026) cover security, content that infringes rights, and
other companies' content and terms (10.1, 11.2, 11.8) [19]. A program that saves YouTube videos is likely to be refused or
removed. A Store edition would realistically have to leave video sites out.

## What has to be signed

| Files (64-bit Intel/AMD) | Program files | Already signed |
|---|---|---|
| Haul and .NET | 473 | 468 by Microsoft; not `Haul.exe`, `Haul.dll`, `Haul.Core.dll`, `haul-cli.exe`, `haul-cli.dll` |
| yt-dlp, unpacked | 120 | 70; 50 aren't (ARM64: 66 of 114, 48 aren't) |
| `ffmpeg.exe`, `ffprobe.exe`, `qjs.exe` | 3 | none |
| Setup program and `unins000.exe` | 2 | none expected |

- About 60 files for each kind of PC, 180 for a release with all three. Certum's 5,000 a month is plenty.
- Leave Microsoft's signatures alone. Trimming or ReadyToRun would rewrite those files and lose them.
- Signing yt-dlp's files means vouching for them: only after checking their published sha256, as `fetch-tools.py` does. Signing them
  changes them, so `installer/LICENSES.txt` must then no longer say "unchanged".
- Inno Setup signs the setup program and the uninstaller itself (`SignTool` in `Haul.iss`).
- **yt-dlp's daily updates come from its makers, with their unsigned files.** Where Smart App Control blocks them, Haul keeps or
  returns to the signed copy that came with it. Such PCs get a newer yt-dlp only with a new Haul, so releases should then be more frequent.
- Shipping yt-dlp unpacked doesn't avoid a block. The one-file program contains the same kind of parts and unpacks them to
  `%TEMP%` at each start. Unpacked they are fixed files, which can be signed one by one.

`scripts/signature-audit.ps1` lists every program file of an installed Haul with its signature.

## Uncertain

- Which file was blocked on the owner's laptop. Protection history there, or the audit script with `-Events`, would tell.
- Whether Certum and SSL.com accept a person in India. No page says no; none says yes.
- Whether SignPath accepts a video downloader, and whether it would sign yt-dlp's files. If not, yt-dlp can stay blocked.
- Whether signing really ends the blocks: it follows from Microsoft's description, but wasn't tested.
- Prices of Sectigo, DigiCert and EV come from a comparison site [13], not from the sellers. The KB5127648 problem [6] and
  eSigner's price were seen only in search results.

## Sources

Date = last update given on the page; otherwise it was read in December 2026.

1. Microsoft, [Smart App Control](https://learn.microsoft.com/en-us/windows/apps/develop/smart-app-control/overview), 2026-10-06
2. Microsoft, [Sign your app for Smart App Control](https://learn.microsoft.com/en-us/windows/apps/develop/smart-app-control/code-signing-for-smart-app-control), 2026-09-28
3. Microsoft Support, [Smart App Control FAQ](https://support.microsoft.com/en-us/windows/smart-app-control-frequently-asked-questions-285ea03d-fa88-4d56-882e-6698afdb7003), read December 2026
4. Microsoft Support, [Smart App Control has blocked part of this app](https://support.microsoft.com/en-us/windows/smart-app-control-has-blocked-part-of-this-app-0729fff1-48bf-4b25-aa97-632fe55ccca2), read December 2026
5. Neowin, [no clean installation needed any more](https://www.neowin.net/news/this-windows-11-feature-no-longer-requires-clean-installing-the-system-to-activate-it/), 2026 (search result only)
6. gHacks, [KB5127648 and Smart App Control](https://www.ghacks.net/2026/10/17/microsoft-confirms-windows-11-kb5127648-update-can-block-users-from-turning-on-smart-app-control/), 2026-10-17 (search result only; the page refused to open)
7. Microsoft, [SmartScreen reputation](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/smartscreen-reputation), 2026-08-17
8. Certum, [Open Source Code Signing in the Cloud](https://shop.certum.eu/open-source-code-signing-on-simplysign.html), read December 2026
9. Certum, [required documents](https://support.certum.eu/en/code-signing-required-documents/), read December 2026
10. SignPath Foundation, [terms](https://signpath.org/terms.html), read December 2026
11. Certum, [Standard Code Signing in the Cloud](https://shop.certum.eu/standard-code-signing-in-the-cloud.html), read December 2026
12. SSL.com, [IV code signing](https://www.ssl.com/products/software-integrity/code-signing/iv/), read December 2026
13. CostGoat, [code-signing price comparison](https://costgoat.com/compare/code-signing), read December 2026
14. Microsoft, [Artifact Signing quickstart](https://learn.microsoft.com/en-us/azure/artifact-signing/quickstart), 2026-11-20
15. Microsoft, [Artifact Signing prices](https://azure.microsoft.com/en-us/pricing/details/artifact-signing/), read December 2026; the price is also in [7]
16. Microsoft, [Store registration for individuals](https://learn.microsoft.com/en-us/windows/apps/publish/whats-new-individual-developer), 2026-04-18
17. Microsoft, [EXE and MSI requirements for the Store](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msi/app-package-requirements), 2026-08-24
18. CA/Browser Forum, [ballot CSC-31](https://cabforum.org/2025/11/17/ballot-csc-31-maximum-validity-reduction), 2025-11-17
19. Microsoft, [Store policies 7.20](https://learn.microsoft.com/en-us/windows/apps/publish/store-policies), 2026-09-15
