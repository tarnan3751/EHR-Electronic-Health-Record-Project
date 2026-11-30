# Local server stack

The whole server architecture on one machine, with Docker Compose: the on-prem primary, the cloud replica, the isolated backup host, and a simulated WAN between them. Run every command below from this folder (`infra/compose`). CI starts this same stack on every push and checks it (see "Continuous integration" in [docs/development.md](../../docs/development.md#continuous-integration)).

## What runs

| Service | Stands in for | Notes |
|---|---|---|
| `onprem-db` | On-prem PostgreSQL 18 primary | Owns every write |
| `migrate` | A deploy's database step | One-shot job that applies `db/policies` and the EF Core migrations to the primary as `ehr_owner` each time the stack starts, and stores the hash of `EHR_LAB_KEY` or none; "Exited (0)" means the database is up to date. Both apps start only after it. |
| `onprem-app` | On-prem app | On-site clinicians reach it directly |
| `cloud-db` | Cloud hot standby | Clones the primary over the WAN on first start, then streams from it |
| `cloud-app` | Cloud app | Reached only through the simulated internet |
| `barman` | Isolated backup host | Streams WAL and takes base backups; listens on nothing |
| `wan` | Tailscale and the internet | [Toxiproxy](https://github.com/Shopify/toxiproxy): the only path between sites, with latency on every link |
| `wan-latency` | | One-shot job that sets the latency each time the stack starts; "Exited (0)" means it worked. `cloud-app` starts only after it. |
| `lab` | A lab's system on the clinic's network | The simulated lab (`src/Ehr.Lab.Simulator`): asks the on-prem app for the lab orders waiting for results and files synthetic results for them, a few seconds after each is signed. Only with `EHR_LAB_KEY` in `.env`; without it, its log says it isn't running, and it waits doing nothing. No port; read-only apart from a tmpfs; given the public certificate it pins and nothing else from `certs/` |
| `mail` | The clinic's mail relay | [Mailpit](https://mailpit.axllent.org/): catches every email the on-prem app sends and shows them at http://127.0.0.1:8025; delivers nothing |
| `llama` | K2 Horizon 7B in llama.cpp's `llama-server`, on the on-prem server | Opt-in `ai` profile, on a network with no internet access |
| `dictation` | The dictation sidecar on the on-prem server: MedASR (Whisper for a dictation in Spanish), then K2 Horizon through `llama`, then the checks on what it proposes (`src/Ehr.Dictation/sidecar`) | Opt-in `ai` profile, on the same network as `llama`; only the on-prem app reaches it, with a key. Keeps nothing: its file system is read-only apart from a tmpfs |
| `prometheus`, `alertmanager`, `blackbox`, `postgres-exporter`, `node-exporter` | Monitoring, on the cloud server; `node-exporter` here stands in for the backup server's, which reports Barman's state | Opt-in `monitoring` profile: watches the sites, the link to the clinic, replication, backups and the disk, and emails the administrators (below, "Monitoring") |
| `restore-db` | A restored copy of the primary | Opt-in `restore` profile, for a restore: `restore-drill.cs` starts it, or you do by hand (below) |

Both apps run the same image; `Ehr__Site` and the connection string decide how each behaves. The on-prem app reads and writes the primary as `ehr_app`. The cloud app reads the replica as `ehr_read` and forwards saves to the on-prem app across the WAN link, which it calls `onprem.example.com`; right after a save, that person's pages come from the on-prem app too, until the replica has the change; so do the desktop app's reads after its own writes, which it marks with a header rather than a cookie (`Ehr-Last-Save`, [Desktop API](../../docs/apis.md#desktop-api)). Pages that read patient data come from the replica as well; the cloud app records those reads in its own audit queue and ships them to the on-prem app.

Dictation is on-prem only: the cloud app forwards its requests to the on-prem app, which calls the `dictation` sidecar, which calls `llama`. Listening to a visit (UC 23), which ships switched off, is on in this stack (`Ehr__Ambient__Enabled` in `compose.yaml`), since its data is synthetic.

The lab is on-prem only too: `lab` calls the on-prem app at https://ehr.example.com:8443, its name on the `onprem` network, with the key from `EHR_LAB_KEY`, which the on-prem app is given as `Ehr__Lab__Key` and the migration job stores as a hash. The cloud app has no lab door. With the key set, a lab order signed on either site gets its results within half a minute; `docker compose stop lab` stops it, and results are then entered by hand on the order's results page. If orders are signed and the lab is handed none, a session left open in a transaction on the primary is holding the hand-over back until it ends (one of `ehr_app` or `ehr_read` left idle is ended after a minute; the superuser's or `ehr_owner`'s isn't): `docker compose exec -u postgres onprem-db psql -c "select pid, usename, application_name, state, xact_start from pg_stat_activity where backend_xid is not null order by age(backend_xid) desc"` shows it first. See "Lab interface" and "Simulated lab" in [docs/apis.md](../../docs/apis.md#lab-interface).

**Signing in.** On its first start the on-prem app creates one admin account from `EHR_BOOTSTRAP_ADMIN_EMAIL` and `EHR_BOOTSTRAP_ADMIN_PASSWORD` in `.env`. Sign in with it at https://ehr.example.com:8443: it asks for a new password, then for an authenticator app (any TOTP app; the page shows the key), then shows recovery codes once. From **Staff** it creates the other accounts, each with a one-time setup link. A staff account can add a passkey at **Passkeys** and use it in place of the code at https://ehr.example.com:8443 and https://ehr-remote.example.com:9443 alike (never the portal's address); a browser offers one only if it trusts the stack's certificate, which `mkcert -install` (setup step 3) arranges. `docs/UC11.md` has a by-hand check. Patients register at https://portal.example.com:9443/portal/register with the enrollment code a clinician issues from the chart; the confirmation email lands in Mailpit.

## One-time setup

1. **Docker Desktop memory.** The core stack uses about 150 MB, so Docker's default is plenty; the `monitoring` profile adds about 300 MB. For the `ai` profile, give Docker at least 10 GB, or 18 GB with Whisper installed for Spanish dictation: llama about 7 GB, the `dictation` service up to its cap of 10 GB and the core stack's 150 MB come to just over 17 GB. The cap is the container's peak measured with Whisper and the speaker model loaded under a full load, 7.28 GiB with the page cache (5.19 GiB without it), plus 25%, rounded up (`uv run src/Ehr.Dictation/measure_memory.py`, which says what it needs; `compose.yaml` says when and how it was measured). Measuring it doesn't need the 18 GB: it may be made with only `dictation` in Docker and llama-server running natively on the Mac, as in the Spanish eval (`--llama-url http://host.docker.internal:8080`), as it was, under Docker's 11.67 GiB: the cap is the dictation container's own limit, and llama's memory is never in that container's, so it measures the same peak with less of Docker's memory. A session that times out waiting for the model server leaves the peak sound, since its audio has gone through every model in the container and the model server isn't in it; the script still calls such a load not whole and gives no cap, so the owner reads the peak it reports. The script refuses a cap above Docker's memory and gives no cap from a peak within 1.5 GB of it. On macOS: Settings → Resources. On Windows: `memory=` in `%UserProfile%\.wslconfig`.
2. **Settings file.** Copy `.env.example` to `.env`. The defaults work; `.env` is gitignored. If you already have a `.env`, copy over any lines it's missing from `.env.example`; Compose names the missing setting if you don't. `EHR_LAB_KEY` is optional, so Compose doesn't ask for it: without it there is no lab, and the stack runs as before.
3. **Certificates.** Install [mkcert](https://github.com/FiloSottile/mkcert) (macOS: `brew install mkcert`; Windows: `winget install FiloSottile.mkcert`), then:
   ```
   mkcert -install
   mkcert -cert-file certs/example.com.pem -key-file certs/example.com-key.pem example.com "*.example.com" onprem-db cloud-db wan localhost 127.0.0.1
   cp "$(mkcert -CAROOT)/rootCA.pem" certs/rootCA.pem
   ```
   One certificate serves the three sites and both databases, which is why it also names the containers: `onprem-db`, `cloud-db`, and `wan`, the WAN link the replica and Barman reach the primary through. `rootCA.pem` is what the apps, the migration job, the replica and Barman verify it against (see [Encryption](#encryption)). On macOS, also run `chmod 644 certs/example.com-key.pem`: the app runs as a non-root user and mkcert makes the key readable only by you. It's a local-only certificate, and `certs/` is gitignored. If your certificate predates the databases using TLS, run the two commands again and reset the stack (`down -v`, below): the replica records how it connects when it is first cloned.
4. **Hosts file.** Add this line to `/etc/hosts` (macOS, with `sudo`) or `C:\Windows\System32\drivers\etc\hosts` (Windows, as administrator), and remove it when you're done:
   ```
   127.0.0.1 ehr.example.com ehr-remote.example.com portal.example.com
   ```

## Start and stop

| Command | What it does |
|---|---|
| `docker compose up -d --build` | Builds and starts everything. The first start takes a few minutes. |
| `docker compose --profile "*" down` | Stops everything and keeps the data. |
| `docker compose --profile "*" down -v` | Stops everything and deletes all data, for a fresh cluster next time. |

`--profile "*"` makes sure `llama`, `restore-db` and the monitoring profile stop too; without it, `down -v` can't delete a volume they still use.

Add `--wait` to `up` to return only once every container is running and healthy, as CI does.

**After pulling changes to `postgres/primary/initdb`:** those scripts only run when the primary's volume is first created, so reset once with `docker compose --profile "*" down -v`. The change that added `ehr_owner` is one of these.

On a fresh database, the `migrate` log shows `Failed executing DbCommand` for `ehr.__ef_migrations_history`. That's harmless: EF Core reads its history table before creating it.

In VS Code, the same three are under Terminal → Run Task: "Server stack: start", "Server stack: stop" and "Server stack: reset".

## Addresses

| Address | Path it simulates |
|---|---|
| https://ehr.example.com:8443 | On-site clinician: the LAN, straight to the on-prem app |
| https://ehr-remote.example.com:9443 | Off-site clinician: the internet, to the cloud app |
| https://portal.example.com:9443 | Patient portal: the internet, to the cloud app. Its pages are under `/portal`, where this address goes |
| `127.0.0.1:15432` / `15433` | Primary / replica, database `ehr`: log in as `ehr_app` (primary only) or `ehr_read`, with the passwords in `.env`, over TLS (the certificate also names `localhost` and `127.0.0.1`) |
| http://127.0.0.1:8474 | Toxiproxy API, to change latency or cut links |
| http://127.0.0.1:8025 | Mailpit: the emails the on-prem app sent, and the monitoring profile's alerts |
| http://127.0.0.1:9090 / 9093 | Prometheus / Alertmanager, with the `monitoring` profile |

The desktop app syncs with the first two: the on-prem address when it answers, the cloud address otherwise.

Everything binds to `127.0.0.1`. For a superuser shell, use `docker compose exec -u postgres onprem-db psql` (or `cloud-db`); superuser logins over the network are refused.

## Test accounts

`test-accounts.cs` sets up example accounts through the web app's own pages, as a person would: the bootstrap admin from `.env` (its new password and authenticator), a clinician it invites at **Staff** (setup link, password, authenticator), and a patient that clinician adds to their panel and issues an enrollment code to, registered at the portal and confirmed from Mailpit. The patient comes from the synthetic clinic, so seed it first ("Synthetic data and the benchmark" in [docs/development.md](../../docs/development.md#synthetic-data-and-the-benchmark)). Opening that patient's chart records an emergency access with the reason "Setting up a test portal account on the local stack", and adds the patient to the clinician's panel; both appear in the audit log.

Run `setup` before anyone signs in as the bootstrap admin by hand: once the admin has been set up by hand, `setup` can't take it over.

| Account | Email | Password |
|---|---|---|
| Admin | `admin@example.com` (`EHR_BOOTSTRAP_ADMIN_EMAIL`) | `local-admin-test-1234` |
| Clinician | `clinician@example.com` | `local-clinician-test-1234` |
| Patient, MRN `SYN0000001` | `patient@example.com` | `local-patient-test-1234` |

These are example accounts for this local stack with synthetic data only, the same on every machine; never create them on a server anyone else can reach. The script refuses any address but the stack's.

| Command | What it does |
|---|---|
| `dotnet run test-accounts.cs -- setup` | Creates the accounts. Run again, it signs in with each account in the file, creates any not made yet, and finishes an authenticator enrollment or email confirmation left half done; it never deletes or resets anything, and says what to do about an account the stack has but the file doesn't. `--help` lists the options, such as another email, password or MRN. |
| `dotnet run test-accounts.cs -- code` | Prints each account's email and password, and the staff accounts' current authenticator codes. |

The authenticator secrets and recovery codes are made by the stack at enrollment, so they differ on every machine and are never committed: they are kept, with each account's email and password, in `test-accounts.json` in this folder, which is gitignored and, on macOS, readable only by you (on Windows it has the folder's permissions). A code changes every 30 seconds; run `code` as you sign in, or add the secret from the file to an authenticator app. A reset (`down -v`) deletes the accounts and the seeded clinic with everything else, so delete `test-accounts.json` with it and seed the clinic again; `setup` says so when an account in the file can't sign in.

## Demonstration data

`demo-data.cs` fills the stack with a believable clinic day for a demonstration, after `test-accounts.cs -- setup`: run `dotnet run demo-data.cs`. It signs in as the test clinician and the test patient and works through the web app's own pages, as they would, so everything it adds passes the same authorization, row-level security, audit trail and write triggers as a person's work; it never connects to the database. It refuses to start until the test accounts are set up, and refuses any address but the stack's. `--help` lists the options, such as another accounts file or certificate. It adds, in this order:

1. **The clinician's panel:** `SYN0000001` to `SYN0000025` on **My patients**, each added from its chart as a clinician does, so each records an emergency access with the reason "Adding to my patients for the demonstration clinic on the local stack": the admin's inbox gets one to review for each, and each patient's portal lists it.
2. **The schedule:** today and the next four working days on the clinic's clock, 8 to 12 appointments a day across the panel, and three of today's checked in. The app refuses a time that has passed, so there are no past days, and today's appointments start from whatever time it is.
3. **The test patient (`SYN0000001`):** an allergy, a medication and a diagnosis where the chart has fewer than three of a kind; four sets of vital signs over the past year; three lab orders signed, resulted by hand on their results pages and acknowledged; two signed notes with visit summaries released; a conversation started from each side, each answered; a refill request answered (declined, with a message) and one waiting, and an appointment coming up with a pre-visit form answered and one to fill in, where the patient has none of these already.
4. **The inbox:** results to acknowledge on the first five adult patients after the test patient; portal accounts for the first three, each with an unread message and, where the portal offers one of their medications, a refill request; and a draft note on two more charts.
5. **Lived-in charts:** two sets of vital signs and a signed note on the first six adult patients after the test patient.
6. **Quick text:** `.nad` ("No acute distress.") and `.rtc` ("Return to clinic in 4 weeks, or sooner if symptoms worsen.") on the team's **Quick text** list, to type in a note's section, where the list doesn't have those shortcuts: one it has is left as it is.

It is safe to run again: each step looks at what the pages show (a patient on the panel, an appointment at that time, a note with that text, a conversation with that subject) and adds only what is missing; it never deletes or changes what is there, by hand or from the seed. A run that stops partway is finished by the next. Each step prints what the stack holds and what it added. Notes are signed, messages sent and results filed when the script runs: the app dates them, and only vital signs and a result's collection time can be given a time in the past. The vital signs fall on the 10th of a month and the schedule on the days from today, so a run in a later month or on a later day adds that month's or those days'. The portal accounts it makes (`demo-` and the MRN at `example.com`, such as `demo-syn0000002@example.com`, password `local-demo-patient-1234`) are kept in `demo-accounts.json` in this folder, gitignored and readable only by you like `test-accounts.json`; after a reset it enrolls them again.

## Simulated latency

`.env` sets the latency added in each direction, so a round trip costs twice the value. The defaults are 30 ms for the internet (off-site browsers to the cloud) and 40 ms for the WAN (cloud and backup to on-prem). Change them in `.env` and run `docker compose up -d` again.

To change a link while the stack runs:

```
docker compose exec wan /toxiproxy-cli toxic update --toxicName latency_downstream --attribute latency=2000 wan_replication
docker compose up -d --force-recreate wan-latency     # back to the .env values
```

The links are `internet_to_cloud_app`, `wan_cloud_to_onprem_app`, `wan_replication` and `wan_backup`.

Two limits: Toxiproxy accepts each TCP connection locally, so a new connection's handshake costs no extra round trip, and it only carries TCP, so HTTP/3 can't be tested here.

## Failure drills

These follow the failure table in the project overview.

| Event | Start the drill | End it | Alert, with the monitoring profile |
|---|---|---|---|
| On-prem internet link down | `docker compose exec wan /toxiproxy-cli toggle wan_cloud_to_onprem_app`, then the same for `wan_replication` and `wan_backup` | Run the same three toggles again | `ClinicUnreachableFromCloud`, `ReplicaNotStreaming`, `BackupStreamDown` |
| Primary down | `docker compose stop onprem-db` | `docker compose start onprem-db` | `SiteDown` (on-site), `ClinicUnreachableFromCloud` (the on-prem app answers, but can't serve a page), and after 5 minutes `MonitoringTargetDown` (the exporter can't reach the primary) |
| Replica lagging | Raise `wan_replication` latency (see above) | `docker compose up -d --force-recreate wan-latency` | None: lag isn't measured |
| Backup host down | `docker compose stop barman` | `docker compose start barman` | `BackupStreamDown` |
| Cloud box compromised | `docker compose stop cloud-app cloud-db` | `docker compose start cloud-db cloud-app` | `SiteDown` (off-site, portal), `ReplicaNotStreaming` |

With the internet link or the primary down, off-site pages still load from the replica and, within a couple of seconds, say the system is read-only; a save shows "Not saved: the server is unavailable". With the primary down, saving on-site shows the same.

`EHR_ENROLLMENT_KEY` is the key portal enrollment codes are hashed with. An `.env` made before it existed needs the line added (copy it from `.env.example` and change the value), or the stack won't start.

If the two apps' `Ehr:CloudAudit:Key` (`EHR_CLOUD_AUDIT_KEY`) ever differ, as they can on two real servers, off-site pages don't say read-only, since the on-prem app answers, but the reads served off-site pile up in the cloud app's queue, and `docker compose logs cloud-app` says the keys don't match.

To see the effect:

```
docker compose exec -u postgres onprem-db psql -c "select application_name, state, replay_lag from pg_stat_replication"
docker compose exec -u postgres onprem-db psql -c "select slot_name, active, wal_status, safe_wal_size from pg_replication_slots"
docker compose exec -u postgres barman barman check onprem
```

A stopped replica or Barman leaves its replication slot holding WAL on the primary, capped at 2 GB by `max_slot_wal_keep_size`.

## Backup and point-in-time restore

Barman takes a base backup about a minute after its first start and then every 23 hours (`infra/barman/entrypoint.sh`; `BARMAN_BACKUP_EVERY`, in seconds, sets the interval), and streams WAL continuously. It keeps what restoring to any moment of the last 6 days needs (`RECOVERY WINDOW OF 6 DAYS` in `infra/barman/onprem.conf`): every backup that ended in those days, the newest one that ended before them, and the WAL since that one began. `barman cron`, which its loop runs every 30 seconds, deletes the older backups and the WAL before the oldest one kept. So the oldest moment that can be restored is at most 6 days and 23 hours old, plus a little: the next backup starts up to one pass of the loop late (30 seconds and a `barman cron`), a backup made obsolete is deleted at the first pass after it (late by up to the run time of a backup then under way), and a backup that takes longer than the one before moves its end, and the window's edge, later. 6 days + 23 hours + those (two passes, about a minute, and a backup's run time and how much longer it took than the one before) is under 7 days whenever they come to less than an hour, which for this database they do by far: nothing older than 7 days can be restored while backups succeed. If they fail, the last good backup and the WAL since are kept, so the oldest restorable moment grows older until one succeeds: `barman check onprem` and the container's log show it. A base backup that fails keeps whatever it had copied, and Barman's retention never deletes it; the loop deletes one once it is a day old, and says so in the container's log. CI checks the deletion with `compose.backup-drill.yaml`, which has Barman take a base backup at every pass and keep two: never on a stack whose backups are kept. A copy restored as below isn't a backup, and nothing deletes it but its clean-up step. Until that first backup finishes, `barman check onprem` reports `minimum redundancy requirements: FAILED`.

**The restore drill.** `dotnet run restore-drill.cs`, from this folder with the stack up, rehearses a point-in-time restore and fails unless it works; CI's stack job runs it on every push. It waits for `barman check onprem` to pass, writes a row before a time T and another after it into a database of its own (`restore_drill`, never `ehr`), notes a few of `ehr`'s tables' counts and checksums at T, ships the WAL in progress, and restores the newest base backup that ended before T, with the WAL after it, to T, inside the Barman volume, into `restore-db`. It checks that the copy started, holds the row from before T and not the one from after, replayed nothing after T, and has those tables as they were at T; then it removes `restore-db` and its volume, deletes the restored copy and drops `restore_drill`, whether it passed or not. Before it starts, it says so and removes any `restore-db` and anything at `/var/lib/barman/restore` left from before: don't run it during a restore by hand, which it would lose. A restore only goes forward from a base backup, so a backup newer than T is no use: it takes an older one, and says plainly when none ended before T. It runs `docker compose` here as you would, so `COMPOSE_PROJECT_NAME` and `COMPOSE_ENV_FILES` point it at another stack. Run it on a stack nobody is writing to: a write to those tables at the instant of T makes it fail, naming the table.

To restore by hand, as you would when one is needed:

1. Note the time you want to go back to:
   `docker compose exec -u postgres onprem-db psql -Atc "select now()"`
2. Make the changes you want to undo.
3. Ship the WAL that's still in progress:
   `docker compose exec -u postgres barman barman switch-wal --force --archive onprem`
4. Restore to that time, from the newest base backup that ended before it (`barman list-backups onprem` lists them, and `barman show-backup onprem <ID>` gives each one's end time; a backup that ended after the time can't reach it):
   `docker compose exec -u postgres barman barman recover onprem <that backup's ID> /var/lib/barman/restore --target-time "<the time from step 1>"`
5. Start the restored copy and compare row counts. It pauses read-only at the target time:
   `docker compose --profile restore up -d restore-db`, then `docker compose exec -u postgres restore-db psql -d ehr`
6. Clean up (`-v` removes the empty volume the postgres image declares, too):
   `docker compose --profile restore rm -sfv restore-db`, then `docker compose exec -u postgres barman rm -rf /var/lib/barman/restore`

## Monitoring

The opt-in `monitoring` profile is what the cloud server runs to watch the whole system (`infra/deploy/README.md`): Prometheus, Alertmanager, and three exporters, all Apache-2.0, at the versions `compose.yaml` pins. Start it with the rest: `docker compose --profile monitoring up -d`. Set `MONITOR_PASSWORD` in `.env` before the primary's first start: the primary gives it to the `monitor` role then (`postgres/primary/initdb`), and without it `postgres-exporter` refuses to start. A stack set up before this profile existed has no such role. To add it and lose nothing, run what the init script runs, giving the password at psql's prompt so it is on no command line: `docker compose exec -u postgres onprem-db psql -d postgres -c "CREATE ROLE monitor WITH LOGIN CONNECTION LIMIT 3"`, then `docker compose exec -u postgres onprem-db psql -d postgres`, and in it `\password monitor` (the `MONITOR_PASSWORD` from `.env`); then `docker compose up -d --force-recreate onprem-db`, so the primary reads the `pg_hba.conf` line that lets the role in (its data stays in its volume). Or reset the stack with `docker compose --profile "*" down -v`, which deletes all of its data: the databases, the backups and the accounts.

- **What it watches** (`infra/monitoring/prometheus.yml`, every 15 seconds): each site's sign-in page over HTTPS, verified against the stack's root, from the clinic's network and the cloud's (`blackbox`); the on-prem app as the cloud app reaches it, through the WAN link; the primary's replication slots, read by `postgres-exporter` as `monitor`, a role with no table privileges and no replication, over TLS, with every other collector off so nothing reads a table or a statement; the disk, and Barman's state, which its loop writes after each pass for `node-exporter` (`infra/barman/entrypoint.sh`); on real servers that is the backup server's `node-exporter`, which Prometheus on the cloud server reads over Tailscale. Nothing it collects is patient data.
- **Where alerts go:** by email, through Mailpit here (http://127.0.0.1:8025), to `admins@example.com` (`infra/monitoring/alertmanager.yml`). An email names the alert, the site, slot, host or certificate, and when; never a patient or anything from the record. A real server sends through an outside relay instead (`infra/deploy/alertmanager.example.yml`).
- **Its pages:** Prometheus at http://127.0.0.1:9090 (the alerts' state under Alerts) and Alertmanager at http://127.0.0.1:9093, both on 127.0.0.1 only; the links in an alert email go to them (`--web.external-url`). The exporters publish nothing.
- **To see one work:** with the profile up, `docker compose stop cloud-db`; about three minutes later an email for `ReplicaNotStreaming` is in Mailpit (2 minutes' wait, a scrape and Alertmanager's 30 seconds); `docker compose start cloud-db` ends it, and a resolved email follows within 5 minutes (Alertmanager's `group_interval`). Stopped again before that email, the replica's alert is the same one still firing to Alertmanager, which doesn't email it again for 4 hours (`repeat_interval`). CI's stack job does the same on a fresh stack on every push; on the development Mac, under other agents' test suites, the email came 167 seconds after the stop.

| Alert | When (`infra/monitoring/alerts.yml`) | What it means for the clinic | What to do |
|---|---|---|---|
| `SiteDown` | A site's sign-in page hasn't answered 200 for 2 minutes | On-site staff, off-site staff or patients (the alert says which) can't use that site | Look at that app's and its database's logs (`docker compose logs onprem-app onprem-db`, or the cloud's) |
| `ClinicUnreachableFromCloud` | The cloud's probe of the on-prem app, through the WAN link, has failed for 2 minutes | Off-site is read-only: saves are refused, off-site reads' audit events wait in the cloud app's queue (UC 2) | Check the clinic's internet link and Tailscale, then the on-prem app |
| `ReplicaNotStreaming` | Nothing has been connected to the `cloud_replica` slot for 2 minutes | Off-site pages show the record as it was when it stopped, getting older; the primary keeps its WAL up to 2 GB, past which the replica must be cloned again | Check `cloud-db` and the link; `select slot_name, active, wal_status, safe_wal_size from pg_replication_slots` on the primary |
| `BackupStreamDown` | Nothing has been connected to the `barman` slot for 5 minutes | Changes since aren't backed up: a restore can't reach now | Check `barman` and the link; `barman check onprem` |
| `BackupsUnhealthy` | `barman check onprem` has failed for 30 minutes (long enough for a first base backup) | A backup failed, none exists, or WAL isn't arriving | `barman check onprem` says which check fails; the container's log says why |
| `BackupStateMissing` | Barman hasn't reported its state for an hour (it writes it only after a pass of its loop) | A first base backup is still running or stuck, or Barman or the node exporter is down, so the two rules above have nothing to read | The container's log and `barman list-backups onprem` |
| `BackupTooOld` | The last base backup that succeeded began over 25 hours ago (one is taken every 23) | The 6-day restore window, and nothing older than 7 days being restorable, depend on new backups | `barman list-backups onprem` and the container's log |
| `DiskFilling` | A filesystem the host's exporter reports has had under 15% free for 10 minutes | A full disk stops the database or the backups | Free space or grow the disk before it fills |
| `CertificateExpiring` | A site's certificate has had under 14 days left for an hour | Browsers and the desktop app will refuse the site | Renew it (`infra/deploy/README.md`, "Certificates") |
| `MonitoringTargetDown` | Prometheus hasn't been able to scrape an exporter for 5 minutes | The alerts that read it can't fire | `docker compose logs` of that exporter |

Not watched: how far the replica is behind while it streams, how many audit events wait in the cloud app's queue (its cause, the link, is), and anything while the monitoring host itself is down.

## AI profile

1. Download the models once, from the repository folder: `uv run src/Ehr.Dictation/setup_models.py` (see "Dictation models" in [docs/dictation.md](../../docs/dictation.md#dictation-models)). It puts K2 Horizon in `infra/compose/models/`, MedASR in `infra/compose/models/medasr/`, the speaker model in `infra/compose/models/speaker/`, and prints the `LLAMA_MODEL_FILE` value. Set that, `LLAMA_API_KEY` and `DICTATION_API_KEY` in `.env`. For dictation in Spanish, also `uv run src/Ehr.Dictation/setup_models.py --only whisper`, which puts Whisper in `infra/compose/models/whisper/`; without it `dictation` starts and refuses Spanish. The models folder is gitignored; `llama` refuses to start without its key, and `dictation` without both keys or with a MedASR, a Whisper or a speaker model that isn't the one `models-manifest.json` records. Without the speaker model, or with recorded weights it can't load, dictation works and listening to a visit is refused.
2. Start with `docker compose --profile ai up -d --build`. `dictation` is healthy once MedASR, and Whisper if it is installed, have loaded; the on-prem app's dictation API answers that dictation is unavailable until then, and whenever the profile isn't running.
3. On a machine with an NVIDIA GPU, add the override file:
   `docker compose -f compose.yaml -f compose.nvidia.yaml --profile ai up -d --build`

Docker can't use an Apple Silicon or AMD GPU, so there `llama` runs on the CPU. "Dictation server hardware" in [docs/dictation.md](../../docs/dictation.md#dictation-server-hardware) covers the faster native options. MedASR runs on the CPU in every case; it's small. Whisper does too in Docker, in fp32, which is slower: it transcribes finished passages only, between pauses.

## Desktop updates

The desktop app checks the servers it was built for for a newer release, and installs one only if it's signed with
the key built into it (the expansion plan's step 20; `src/Ehr.Web/Api/Desktop/DesktopUpdates.cs`). Locally, both apps
serve what's in `infra/compose/desktop-updates/` (gitignored) when started with `compose.desktop-updates.yaml`:

```
docker compose -f compose.yaml -f compose.desktop-updates.yaml up -d --wait
```

The folder holds the release's files and `latest.json`, in Tauri's form, each platform's `url` a file name in the
folder:

```
{
  "version": "1.0.1",
  "notes": "What changed, in a sentence.",
  "pub_date": "2026-11-25T12:00:00Z",
  "platforms": {
    "darwin-aarch64": { "signature": "<the contents of SwiftChart.app.tar.gz.sig>", "url": "SwiftChart.app.tar.gz" },
    "windows-x86_64": { "signature": "<the contents of the setup's .sig>", "url": "SwiftChart_1.0.1_x64-setup.exe" }
  }
}
```

Each site answers with its own address for the file, so off-site copies fetch it from the cloud app. The signatures
are made on the owner's Mac with the updater's private key, never here or in CI (`docs/desktop-install.md`).
`EHR_DESKTOP_MINIMUM_VERSION`, set when starting the stack, makes both apps refuse to sync with an older desktop build,
which then offers the update; its lock and offline charts still work. A build named EHR, from before step 20, says no
version and is refused too. On macOS:
`EHR_DESKTOP_MINIMUM_VERSION=1.0.1 docker compose -f compose.yaml -f compose.desktop-updates.yaml up -d --wait`; in
PowerShell: `$env:EHR_DESKTOP_MINIMUM_VERSION = "1.0.1"; docker compose -f compose.yaml -f compose.desktop-updates.yaml
up -d --wait; Remove-Item Env:EHR_DESKTOP_MINIMUM_VERSION`.

## Encryption

**In transit.** These connections are TLS with the certificate from the one-time setup, verified against its root: browsers and the desktop app to the three sites; both apps and the migration job to their databases (`SSL Mode=VerifyFull`); the replica's and Barman's streams from the primary across the WAN link; and the cloud app's forwarding to the on-prem app. The databases refuse anything else: `hostssl` is the only kind of network line in `postgres/*/pg_hba.conf`, and `postgres/tls.sh` hands PostgreSQL the certificate in the form it accepts. The `ai` profile is the exception: the on-prem app's calls to `dictation`, and `dictation`'s to `llama`, are plain HTTP with an API key, on the `inference` network inside the on-prem server, which has no route out and nothing else on it. To see the database connections:

```
docker compose exec -u postgres onprem-db psql -c "select a.usename, a.client_addr, s.ssl, s.version from pg_stat_ssl s join pg_stat_activity a using (pid) where a.client_addr is not null"
```

In the real deployment the cross-site links also run inside Tailscale, which encrypts them once more.

**At rest.** The keys that protect cookies and form tokens (`ehr.data_protection_keys`) are encrypted with the same certificate before they are stored; both apps hold it, so a copy of the table alone forges nothing. `docker compose exec -u postgres onprem-db psql -d ehr -c "select xml from ehr.data_protection_keys"` shows an `encryptedSecret`, never a key. (A stack set up before this change keeps its older, unencrypted key until that key rotates; `down -v` starts clean.) Each staff and patient account's authenticator key and recovery codes (`ehr.staff_user_tokens`, `ehr.patient_user_tokens`) are encrypted with those keys before they are stored (`ProtectedTokenStore`), so a copy of the table, the replica or a backup can't make sign-in codes; the values start `dp1:`. (Accounts enrolled before that change keep a readable key until they enroll again; `down -v` starts clean.) The desktop app's local copy is SQLCipher, keyed from the OS credential store. PostgreSQL itself does not encrypt its files, and neither does Barman, nor the cloud app's audit queue (the `cloud-audit` volume, which holds who read which patient until the on-prem app has it): the database volumes, the queue and the backups are exactly as encrypted as the disk they live on. On the demo laptop that is FileVault (`fdesetup status` must say `FileVault is On`; Docker Desktop keeps its volumes inside your home folder, so they are covered), on a Windows PC BitLocker, and on the rented cloud servers the provider's encrypted volumes or LUKS. Check it before the demo: for the databases and the backups, "encrypted at rest" rests on it.

## What this doesn't reproduce

- **Tailscale:** the Docker networks copy who can reach whom, not Tailscale's device identity or access rules. The rules for a real deployment are in `infra/tailscale/policy.hujson`, checked for syntax only (`infra/tailscale/check.cs`) and never applied to a tailnet.
- **DNS and certificates:** the hosts file stands in for split-horizon DNS, and mkcert stands in for the ACME wildcard certificate.
- **Disk encryption:** the volumes are as encrypted as the host's disk, and no more (see [Encryption](#encryption)).
- **Network timing:** the TCP handshake latency and HTTP/3 limits above.
