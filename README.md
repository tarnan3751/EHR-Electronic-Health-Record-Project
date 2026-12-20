<p align="center">
  <img src="docs/media/swiftchart-banner.svg" alt="SwiftChart" width="100%">
</p>

# SwiftChart

SwiftChart is an electronic health record with a clinician web app, a patient portal and a desktop app for macOS, Windows and Linux. It's a course project. All of its data is synthetic, and it isn't meant for clinical use.

All writes go to a PostgreSQL 18 database at the clinic. Off-site staff and the patient portal connect to a cloud server, which has a read-only replica of that database. Dictation runs on models hosted at the clinic.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/media/chart-dark.png">
  <img src="docs/media/chart.png" alt="A patient's chart in the clinician web app: allergies, medications, diagnoses, vital signs, notes, orders, results and appointments" width="100%">
</picture>

## Features

### Clinicians

Clinicians can:

- Search the clinic's patients and keep a panel of their own patients.
- Open a patient's chart, which has allergies, medications, diagnoses, vital signs, results, notes and appointments.
- Add allergies, medications and diagnoses from standard code lists (UNII, RxNorm and ICD-10-CM). The most common matches come up first.
- Sign orders, which are checked for allergies and drug interactions.
- Write and sign SOAP notes, or dictate a note and review each field before it's added.
- Book appointments and check patients in from the schedule.
- Handle new results, patient messages and refill requests from an inbox.

<p>
  <img src="docs/media/order-allergy-check.gif" alt="Placing a medication order: the allergy check stops it and asks for an override reason" width="49%">
  <img src="docs/media/note-quick-text.gif" alt="Writing a SOAP note: a quick text shortcut expands, then the note goes to its signature" width="49%">
</p>
<p>
  <img src="docs/media/inbox.png" alt="The clinician's inbox: new results flagged abnormal, patient messages and refill requests" width="49%">
  <img src="docs/media/schedule.png" alt="The clinician's schedule for the day" width="49%">
</p>

### Patients

Patients register for the portal with a code from the clinic. In the portal they can:

- See their test results, appointments and visit summaries.
- Message their care team and request refills.
- Fill in pre-visit forms.
- Download their record and see who has viewed it.
- Share access with a family member or carer.

<p><img src="docs/media/portal-results.gif" alt="Patient portal test results: a cholesterol result opens to a plain-language explanation, its value and normal range, then the page scrolls to trend charts" width="720"></p>
<p>
  <img src="docs/media/portal-home.png" alt="Patient portal home page with the next appointment, a pre-visit form to fill in, messages and links to visit summaries and the record" width="24%">
  <img src="docs/media/portal-message-thread.png" alt="A patient's conversation with the care team about home blood pressure readings, with the clinician's reply" width="24%">
  <img src="docs/media/portal-who-viewed.png" alt="Who viewed my record: staff views from the audit log, one tagged emergency access" width="24%">
  <img src="docs/media/portal-sharing.png" alt="The Sharing page's form for giving a family member or carer access to the record" width="24%">
</p>

### Administrators

Administrators manage staff accounts and can revoke an account's desktop sign-ins. They can read the audit log, and they review every break-the-glass access from their inbox.

<p>
  <img src="docs/media/audit-log.png" alt="The audit log, with each event's time, user, action and the patient by ID" width="49%">
  <img src="docs/media/emergency-access-review.png" alt="Reviewing a break-the-glass access: the reason given, what was opened, and the review form" width="49%">
</p>

### The desktop app

In the desktop app, a clinician has Patients, Schedule, Offline charts, Inbox and Quick text. An administrator has Inbox, Staff, Audit and Quick text.

A chart there shows vital signs, allergies, medications, diagnoses, orders and results, refill requests, notes, messages and pre-visit forms. It also has proxies, the portal enrollment code, appointment booking and break the glass.

Without a connection, the app can still open the charts it has downloaded. It keeps drafts and recordings on the computer until it can reach a server again.

The app uses the server's `/api/desktop` API and syncs quick text through `/api/sync`.

### Other systems

Other systems can connect in two ways. A clinician's client app can read a patient's record through a read-only FHIR R4 API. A lab's system can collect lab orders and send back their results. In the local stack, a simulated lab stands in for a real one.

[docs/features.md](docs/features.md) lists what's built and what isn't. Each use case has its own document, listed under [Documentation](#documentation).

## Quick start

You need Docker Desktop, the .NET 10 SDK and [mkcert](https://github.com/FiloSottile/mkcert). The full list for development is under [Setup](docs/development.md#setup).

1. Do the one-time setup from `infra/compose`. Copy the settings file and create the certificates:

   ```
   cp .env.example .env
   mkcert -install
   mkcert -cert-file certs/example.com.pem -key-file certs/example.com-key.pem example.com "*.example.com" onprem-db cloud-db wan localhost 127.0.0.1
   cp "$(mkcert -CAROOT)/rootCA.pem" certs/rootCA.pem
   ```

   On macOS, also run `chmod 644 certs/example.com-key.pem`. Then add this line to `/etc/hosts` (macOS) or `C:\Windows\System32\drivers\etc\hosts` (Windows, as administrator):

   ```
   127.0.0.1 ehr.example.com ehr-remote.example.com portal.example.com
   ```

2. Start the stack from `infra/compose`. The first start takes a few minutes.

   ```
   docker compose up -d --build --wait
   ```

3. Load the synthetic patient data. Run this from the repository folder, with the `EHR_OWNER_PASSWORD` from `infra/compose/.env`. In PowerShell, set the variable with `$env:EHR_SEED_CONNECTION = "..."`.

   ```
   export EHR_SEED_CONNECTION="Host=127.0.0.1;Port=15432;Database=ehr;Username=ehr_owner;Password=<EHR_OWNER_PASSWORD>;SSL Mode=VerifyFull;Root Certificate=infra/compose/certs/rootCA.pem"
   dotnet run -c Release --project bench/Ehr.Bench -- seed
   ```

4. Create the test accounts and then the demo data, from `infra/compose`. Run `setup` before anyone signs in as the admin by hand.

   ```
   dotnet run test-accounts.cs -- setup
   dotnet run demo-data.cs
   ```

| Address | What it is |
|---|---|
| https://ehr.example.com:8443 | Clinical app, on-site (the on-prem app) |
| https://ehr-remote.example.com:9443 | Clinical app, off-site (the cloud app, reading the replica) |
| https://portal.example.com:9443 | Patient portal |
| http://127.0.0.1:8025 | Mailpit, which catches the email the stack sends |

| Account | Email | Password |
|---|---|---|
| Admin | `admin@example.com` | `local-admin-test-1234` |
| Clinician | `clinician@example.com` | `local-clinician-test-1234` |
| Patient, MRN `SYN0000001` | `patient@example.com` | `local-patient-test-1234` |

Staff sign-ins also ask for an authenticator code. To get the current codes, run `dotnet run test-accounts.cs -- code` from `infra/compose`. Every patient's MRN starts with `SYN`.

To stop the stack and keep its data, run `docker compose --profile "*" down` from `infra/compose`. Add `-v` to delete its data as well. If you do, also delete `test-accounts.json` and start again from step 3.

[infra/compose/README.md](infra/compose/README.md) has more on the local stack, including the demo data, failure drills, backups, monitoring and the `ai` profile.

## What's in the repository

| Folder | Contents |
|---|---|
| `src/` | The web app (ASP.NET Core Razor Pages with htmx), its domain and data layers, the shared design library, the desktop app (Tauri 2), the dictation sidecar (Python) and the simulated lab |
| `tests/` | Security, data and web tests, which run against a real PostgreSQL 18 in a container, plus architecture tests |
| `db/` | EF Core migrations, hand-written policies (row-level security, triggers, roles, grants) and reference data |
| `infra/` | The local server stack, the migration job, the backup image, monitoring, Tailscale rules and the deployment guide |
| `bench/` | The synthetic data seed and the render-time benchmark |
| `eval/` | The dictation test set, its scoring and results |
| `tools/` | Scripts for the brand tokens and the reference data |
| `docs/` | Use cases, the brand guide, the expansion plan, release notes and the guides below |

The full layout is in [docs/development.md](docs/development.md#repository-layout).

## Development

From the repository folder, with Docker running:

```
dotnet build Ehr.slnx --configuration Release
dotnet test --solution Ehr.slnx --configuration Release --no-build
dotnet format Ehr.slnx
```

The tests start their own PostgreSQL 18. The browser tests need Chromium. Install it after the build with `pwsh tests/Ehr.Web.Tests/bin/Release/net10.0/playwright.ps1 install --with-deps chromium`. For the desktop app, run `cargo test` from `src/Ehr.Desktop/src-tauri`. Run the Python tests from the repository folder:

```
uv run --no-project --python 3.12 --with pytest --with "huggingface_hub>=2.2,<3" python -m pytest src/Ehr.Dictation/tests
uv run --project src/Ehr.Dictation/sidecar pytest src/Ehr.Dictation/sidecar/tests
uv run --project eval pytest eval/tests
```

After changing `docs/brand/tokens.json`, the shared stylesheet, a font or a logo, run `dotnet run tools/brand/sync.cs`.

[AGENTS.md](AGENTS.md) has the conventions for every change. [docs/development.md](docs/development.md) covers:

- [Running the apps](docs/development.md#running-the-apps) outside the stack, and the VS Code tasks
- [Database changes](docs/development.md#database-changes): migrations, policies and grants
- [Synthetic data and the benchmark](docs/development.md#synthetic-data-and-the-benchmark)
- [Continuous integration](docs/development.md#continuous-integration) and how changes reach `main`

CI (`.github/workflows/ci.yml`) runs on every push and on every pull request into `main`. It does the following:

- Builds and tests the web app, and checks its formatting and the brand files.
- Starts the local stack and rehearses a restore.
- Builds, tests and packages the desktop app on macOS, Windows and Linux.
- Runs the dictation tests and the eval gate, and builds the dictation image for both architectures.
- Runs the render-time benchmark.

`main` only accepts reviewed pull requests that pass CI. Each commit on `main` that passes also publishes the container images.

## Desktop app

The desktop app (`src/Ehr.Desktop`) is built with Tauri 2. It stores quick text, offline charts, the patients and charts last shown in its Patients view, and unsent work in a SQLCipher database. The database's key and the sign-in session are kept in the macOS Keychain, Windows Credential Manager, or the Secret Service on Linux (GNOME Keyring or KDE Wallet).

The app syncs with the on-prem app, or with the cloud app when it can't reach the clinic. It makes all of its network calls from Rust.

To run it, start the stack first, then:

```
cd src/Ehr.Desktop/src-tauri
cargo tauri dev
```

[docs/desktop-install.md](docs/desktop-install.md) covers installers, unsigned builds and updates. [UC 7](docs/UC7.md) and [UC 8](docs/UC8.md) describe working offline and syncing.

<p>
  <img src="docs/media/desktop-chart.png" alt="SwiftChart desktop app on macOS showing a patient's chart, online" width="49%">
  <img src="docs/media/desktop-offline.png" alt="The desktop app offline, reading a chart it downloaded earlier" width="49%">
</p>

## Dictation

Dictation only runs on the clinic's server. It uses three models:

- MedASR transcribes English.
- Whisper large-v3-turbo transcribes Spanish (experimental).
- K2 Horizon 7B, running in llama.cpp, sorts the transcript into Subjective, Objective, Assessment and Plan.

The dictation sidecar checks each proposed value against the transcript. The clinician has to accept a value before it goes into the note.

Listening to a visit is off by default, and a clinic has to turn it on. In the local stack, dictation is the `ai` profile, and listening to a visit is already on.

<p><img src="docs/media/dictation-review.png" alt="Reviewing dictated note fields: each proposed Subjective, Objective, Assessment and Plan value beside the transcript words it came from, with Accept and Reject for each" width="100%"></p>

[docs/dictation.md](docs/dictation.md) covers the models, how the pipeline works, running the sidecar outside the stack, the eval and the [dictation server hardware](docs/dictation.md#dictation-server-hardware). [eval/README.md](eval/README.md) describes the test set.

## Deployment and operations

A deployment uses three machines connected over Tailscale:

- A clinic server, which handles all writes.
- A cloud server, which has the read-only replica and monitoring.
- A backup server, which only runs Barman. Keeping it separate means the backups can't be reached from the internet-facing cloud server.

[infra/deploy/README.md](infra/deploy/README.md) is the deployment guide. It hasn't been tried on real servers yet. The local stack can be used to rehearse failures, backups, point-in-time restore and alerts (see [infra/compose/README.md](infra/compose/README.md)).

[docs/configuration.md](docs/configuration.md) lists the settings the apps need outside Development.

## Security model

- Authorization is checked in two places. ASP.NET Core policies cover whole areas of the app, and PostgreSQL row-level security is enabled and forced on every table that holds patient data. A patient can only see their own record, or the one record they have proxy access to. An administrator can't see patient data, and a query with nobody signed in returns nothing.
- Every read of patient data goes through a single reader, which records an audit event. Administrators can review the audit log, which can't be changed at runtime.
- The team chose to let every clinician read every patient at the database level. In the app, a clinician has to break the glass and give a reason to open the chart of a patient outside their panel. An administrator reviews each of these accesses.
- Staff and patients have separate accounts and sign-in pages. Every staff sign-in needs a password and a second factor, which is an authenticator code or, where the clinic allows it, a passkey.

<p>
  <img src="docs/media/patients-search.png" alt="Patient search results: the clinician's own patients tagged Yours, the rest Restricted" width="49%">
  <img src="docs/media/break-the-glass.png" alt="Break the glass: opening a patient outside the panel asks for a reason, audited for four hours" width="49%">
</p>

[AGENTS.md](AGENTS.md) has the full rules. [UC 11](docs/UC11.md) covers sign-in, and [UC 12](docs/UC12.md) and [UC 24](docs/UC24.md) cover breaking the glass and its review. For TLS and data at rest, see "Encryption" in [infra/compose/README.md](infra/compose/README.md#encryption).

## Releases and container images

[Release v1.0.0](https://github.com/tarnan3751/EHR-Electronic-Health-Record-Project/releases/tag/v1.0.0) has desktop installers for macOS, Windows and Linux, with their checksums in `SHA256SUMS.txt`:

| Platform | File |
|---|---|
| macOS, Apple Silicon | `SwiftChart_1.0.0_aarch64.dmg` |
| Windows, x64 | `SwiftChart_1.0.0_x64-setup.exe` |
| Linux, x86-64 | `SwiftChart_1.0.0_amd64.deb` or `SwiftChart_1.0.0_amd64.AppImage` |

The installers are unsigned test builds. They only connect to the local stack's addresses (https://ehr.example.com:8443 and https://ehr-remote.example.com:9443), so the stack from the quick start has to be running. [docs/desktop-install.md](docs/desktop-install.md) explains how to open an unsigned build on a Mac or on Windows, and how to install on Linux.

The Linux app is built and tested in CI, but nobody has run it in a desktop session yet. Its keyring prompts and recording haven't been verified.

The release also has four container images in the GitHub Container Registry:

| Image | What it is |
|---|---|
| `ghcr.io/tarnan3751/ehr-web` | The web app. The on-prem and cloud sites both run it |
| `ghcr.io/tarnan3751/ehr-dictation` | The dictation sidecar |
| `ghcr.io/tarnan3751/ehr-migrate` | The migration job |
| `ghcr.io/tarnan3751/ehr-lab` | The simulated lab |

Each image is built for `linux/amd64` and `linux/arm64` and tagged `1.0.0` and `latest`. To pull one, run `docker pull ghcr.io/tarnan3751/ehr-web:1.0.0`. Every commit on `main` that passes CI also publishes all four images, tagged with the full commit ID and `edge` (see [Published images](docs/development.md#published-images)).

## Documentation

| Document | What it covers |
|---|---|
| [docs/features.md](docs/features.md) | What is built, and what isn't yet |
| [docs/development.md](docs/development.md) | Setup, running the apps, tests, database changes, the benchmark, CI |
| [docs/configuration.md](docs/configuration.md) | Settings |
| [docs/dictation.md](docs/dictation.md) | Dictation models, pipeline, eval and server hardware |
| [docs/apis.md](docs/apis.md) | The FHIR API, the desktop API and the lab interface |
| [docs/desktop-install.md](docs/desktop-install.md) | Installing and updating the desktop app |
| [infra/compose/README.md](infra/compose/README.md) | The local server stack |
| [infra/deploy/README.md](infra/deploy/README.md) | Deploying to a clinic server, a cloud server and a backup server |
| [docs/brand/README.md](docs/brand/README.md) | The brand guide |
| [docs/expansion/PLAN.md](docs/expansion/PLAN.md) | The expansion plan and its decision log |
| [docs/expansion/reference-data.md](docs/expansion/reference-data.md) | The standard code lists and where they come from |
| [eval/README.md](eval/README.md) | The dictation test set |
| [AGENTS.md](AGENTS.md) | Conventions for people and coding agents |

Use cases:

| Number | Use case |
|---|---|
| [UC 1](docs/UC1.md) | Place an order |
| [UC 2](docs/UC2.md) | Read records during an on-site outage |
| [UC 4](docs/UC4.md) | View a patient's chart: editing its lists |
| [UC 6](docs/UC6.md) | View test results |
| [UC 7](docs/UC7.md) | Work offline in the desktop app |
| [UC 8](docs/UC8.md) | Sync the desktop app |
| [UC 9](docs/UC9.md) | Transcribe dictated audio |
| [UC 10](docs/UC10.md) | Structure and validate note fields |
| [UC 11](docs/UC11.md) | Sign in with multi-factor authentication |
| [UC 12](docs/UC12.md) | Open a chart through emergency access |
| [UC 13](docs/UC13.md) | Review AI-proposed note fields |
| [UC 14](docs/UC14.md) | Write and sign a clinical note |
| [UC 15](docs/UC15.md) | Work through the inbox |
| [UC 16](docs/UC16.md) | Schedule an appointment |
| [UC 17](docs/UC17.md) | Answer a patient's message |
| [UC 18](docs/UC18.md) | Give someone proxy access to a record |
| [UC 19](docs/UC19.md) | Read a patient's record through the FHIR API |
| [UC 20](docs/UC20.md) | Receive results from a lab |
| [UC 21](docs/UC21.md) | Answer a refill request |
| [UC 22](docs/UC22.md) | Answer a pre-visit form |
| [UC 23](docs/UC23.md) | Draft a note from a recorded visit |
| [UC 24](docs/UC24.md) | Review an emergency access |
