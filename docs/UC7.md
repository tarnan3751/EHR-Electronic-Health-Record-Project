# UC 7 — Work offline in the desktop app

SwiftChart EHR · Sara Lelo · CS 3354 Software Engineering, Fall 2026

This file records what the expansion plan (`docs/expansion/PLAN.md`) has changed in this use case. The use case itself,
and its first six test cases (TC-UC7-01 to TC-UC7-06, in the desktop app's Rust tests and `DesktopSignInTests.cs`), are
Sara's.

## The window locks when it's left (the plan's step 19a)

The desktop app's window locks as a web sign-in idles out, with the same warning, but it is a lock, not a sign-out:
everything on screen stays as it was underneath, and sync carries on (Tahseen's rulings of 24 November 2026 on step 18,
and 10a, 11b and 12b of 25 November 2026; proposed FR-68). `src/Ehr.Desktop/src-tauri/src/lock.rs` decides when;
`main.rs` refuses the offline charts while it's up; `frontend/js/lock.js` covers the window.

**When it locks**

- **15 minutes after the last key, click or tap, wheel turn or typing in the window**, warned 2 minutes before, as the
  web's `SessionTimes.Idle` and `Warning`. Mouse movement doesn't count, nor does sync. The page tells the Rust side at
  most once every 10 seconds, so the lock may come up to 10 seconds early. Time asleep counts: the timer reads the wall
  clock as well as the monotonic one, which stands still while a Mac sleeps, so a laptop opened after 15 minutes is
  locked already.
- **At the sign-in's 12-hour end**, warned once 2 minutes before ("Keep working" closes that warning for good), or as
  soon as a server says the 12 hours are over (`docs/UC8.md`). Once only: see "Past the 12 hours" below.
- **When the server ends the session** (a changed password, the account locked out or disabled, or the session's 30
  days). Before this step the page was cleared then; now it's kept under the lock for the same clinician.
- **At every launch with a sign-in kept**, so quitting never skips the lock. A sign-in kept by an earlier build, which has
  no record of the lock's, is forgotten at the first launch of this one: sign in again.
- **Never over a recording.** A recording being made, and its save, hold every lock and warning off, for 5 minutes at
  most (the desktop records 60 seconds at most), and count as activity.

**The warning** is the web's session warning (the `sc-dialog` component), in words for a lock: "This window will lock
soon", the countdown, **Stay unlocked** (the focus; Escape does the same)
and **Lock now**.

**What the lock covers.** The app bar and the page are made inert and hidden: nothing in them can be focused, clicked,
selected, found, printed or read by assistive technology, and they're kept exactly as they were, typed text, scroll and
focus included, which come back when it opens. The lock panel fills the window: why it locked, what opens it, when the
offline charts were last updated, whose sign-in it is, and **Sign out** for someone else, which says first that it closes
the offline charts and loses anything typed and not saved. The window's title never names a patient, and the app sends
no notifications. While it's up the app refuses to read the offline charts for the page (a reload or a second copy of
the app gets nothing either); saves already under way finish; sync, uploads included, carries on. Only the lock's own
word opens the window: its events, and the answers to unlocking, locking now and signing out. Each view of the lock
carries a count that moves on with every lock and opening, and the page drops one older than it has shown, so an answer
computed just before a lock can't uncover the page (step 19a's final review).

**What opens it**

| When | What it takes | Checked by |
|---|---|---|
| Within the sign-in's 12 hours | The password | One of the servers the sign-in was made with, when it answers within 5 seconds (`POST /api/desktop/unlock`, below), counting a wrong one towards the account's lockout; otherwise this computer, against its hash |
| Past the 12 hours | A full sign-in: the password and the authenticator code, for the same account | The servers the sign-in was made with; while none can complete one (none answers, or the one that does can't, as the cloud app with the clinic's server cut off), the password alone opens the offline charts |
| After the server ended the session | A full sign-in | The server only |

A server's no stands: once one has said "wrong password" or "locked out", nothing is checked on this computer.

**Only the servers the sign-in was made with** answer for the lock (step 19a's final review). Any server can answer yes
to a password, so the app keeps, with the lock's record, the servers each sign-in was made with (the built-in ones, or
`EHR_SYNC_SERVERS` in a development build), and asks only those. Started with any others, it forgets the kept sign-in and its record before
anything is sent, the token included, and the sign-in form says: "Signed out. The servers changed since you signed in." So the hash on this computer isn't used then either: the lock is gone, and only a sign-in opens the offline
charts. A release build takes HTTPS servers only, so nothing on the computer can stand in for one unauthenticated, and
since step 20 only the ones it was built for (`EHR_BUILD_SERVERS` when it was compiled), so it can't be started pointing
at another server at all; the sign-in form names them ("Signs in to: …"), so a person can see where their password
goes.

**Past the 12 hours with no server** (decided under the plan's first principle: an outage is when the offline chart is
needed, and the password still has to be known). The password alone opens the offline charts, to read and to save
drafts and recordings on this computer, which wait in its outbox. A banner says so, with when the charts were last
updated, and **Sign in now**: "Offline. Sign in when the clinic's server can be reached.",
or "Sign in again." once a server answers. The window isn't locked again each time a server says the 12 hours
are over (the cloud app does, every 10 seconds, while the clinic's server is cut off, and the sign-in itself needs the
clinic's server); its next lock asks for the full sign-in again. The offline charts still close 30 days after the
sign-in, as before.

**The hash on this computer** (`src-tauri/src/unlock.rs`). At each sign-in with both factors the app keeps an Argon2id
hash of the password, never the password: 64 MiB, 3 passes, one lane, a new random salt, about a tenth of a second on an
Apple M5 and under a second on CI's runners (TC-UC7-11). It's kept in the encrypted store with the offline charts, with
the clinician's email (for the full sign-in), when the sign-in was made, and the wrong passwords typed at the lock in a
row: after 5 it waits 15 minutes, after 10 only a full sign-in opens it, wherever it's checked; nothing is deleted. It goes at sign-out, and is
cleared when the server ends the session. It adds nothing against someone who can already read the store, who can read
the charts in it directly; it's a target for guessing the password away from the app, at Argon2id's cost per guess. The
lock is against someone at an unattended computer, not encryption.

**Known limits**

- An unlock made on this computer, with no server, isn't in the audit log.
- The app doesn't lock at the moment the computer sleeps or its screen locks; the computer's own lock covers it then, and
  the time asleep counts towards the 15 minutes.
- A minimized window's tile in the Dock, or a window coming back from out of sight, may show its last picture for a moment
  before the lock draws. Not yet seen by a person: the hands-on check (`docs/expansion/19a-hands-on-check.md`) looks.
- On Windows, WebView2's own keys stay on: Ctrl+R reloads the page, losing anything typed, as before this step, and comes
  back locked; Ctrl+P and Ctrl+F find nothing while it's locked. Windows behaviour is unverified by hand until step 20's
  check on a Windows PC.
- After the lock's last control, Tab can reach the window itself before coming back round; nothing of the page.

## An administrator in the desktop app

Administrators sign in to the desktop app too (`docs/UC11.md`). An administrator's sign-in has no Patients view and no
offline charts: the app offers them, and their links in the app bar, only to an account whose sign-in names the Clinician role, one with both
roles included, or names no roles, as a sign-in from a server older than this doesn't. An administrator's sign-in is
offered the web's admin pages as the app's own screens instead, **Inbox**, **Staff** and **Audit**, in the web app bar's
order, and opens on **Staff**, as the web app does; an account with both roles has both sets, and opens on **Patients**.
They show what the pages show, in their words, from the desktop administration API (`docs/UC11.md`): the staff list and
its actions, an account's desktop sign-ins and revoking them, the audit log with its filters and paging, an emergency
access's review, and the administrator's inbox. Nothing of them is kept on the computer, so they need a server: without
one a screen says so, with **Try again**. A change the server doesn't confirm is said as a warning and never sent again
by itself, and the list is read again so the administrator can see whether it was made. The lock covers these screens as
any other, and unlocking returns to the same one; an answer that arrives after the lock or a sign-out is never drawn.
The lock is the same as a clinician's: it locks after 15 idle minutes, at the sign-in's 12-hour end and
at every launch, opens with the password, checked by the servers or, with none, against the hash on this computer, and
after the 12 hours asks for a full sign-in; the sign-in's 30 days, its `offlineAccess`, are how long the password alone
opens it without a server. Offline, the password alone then opens Quick text, which holds nothing of a patient's. The
lock's record is kept under the account's id, which `offlineAccess` carries for an administrator too, so the remote wipe
reaches an administrator's computer as it does a clinician's.

## The server's check of the lock's password (the plan's step 19a)

`POST /api/desktop/unlock`, with the desktop session's token and `{"password": …}`, checks the password the app's lock
asks for (Tahseen's ruling 11b of 25 November 2026, proposed FR-68; `src/Ehr.Web/Api/Desktop/DesktopApi.cs`,
`DesktopSessions.UnlockAsync`).

- **Whose password.** The token's account's. The request names no account, so it can't be used to learn which addresses
  have one.
- **The answers.** 204 when it's right. 403 with the reason when it's wrong ("Wrong password.") or the account is now
  locked out ("Account locked. Try again in 15 minutes."): the token was good, so
  this isn't a 401, which always means the token was refused. Once the sign-in is 12 hours old the token is refused with
  `Ehr-Sign-In: ended` (`docs/UC8.md`), and the lock asks for a full sign-in instead.
- **As sign-in counts it.** A wrong password counts towards the account's lockout (5, then 15 minutes, on every site and
  the desktop app alike), and a right one clears the count, as the sign-in's password step does. The path is
  rate-limited per address with the sign-ins (`AccountRateLimits.cs`).
- **Recorded.** Each unlock is an `unlock` event, each wrong password a `sign_in_failed` one ("wrong password"), both with
  the desktop session and its device in their details, as the desktop sign-in's are.
- **Off-site.** The cloud app forwards it to the on-site app, which records it. While the clinic's server can't be
  reached, the cloud app answers 503.

## When the offline charts were last updated (the plan's step 19a)

The offline charts are refreshed only by **Download my charts**; nothing in the background refreshes them. Since step
19a stops every sync 12 hours after a sign-in until the next one (`docs/UC8.md`), a computer left running can hold a
copy older than it would have, so the offline charts now say how old they are: "Offline charts updated 2026-11-25
14:05 CST.", on the clinic's clock as the charts' own times are (step 10d), under the section's description. The time is
recorded with each download, by this computer's clock, in the encrypted store (`charts.rs`); charts downloaded by an
earlier build say "Offline charts updated: date unknown.", until they are downloaded again.

## The Patients view

A clinician's sign-in opens on **Patients**, first in the app bar as on the web: the app's own screens for the web's
patients page and chart, read-only, over the server's patients API (see "Desktop API" in
[docs/apis.md](apis.md#desktop-api)), which the cloud app answers from its copy with the clinic's server cut off. The
server decides who may read what and records every read; the app keeps what it answered in the encrypted store and shows
that when no server answers (`src-tauri/src/patients.rs`, `frontend/js/patients/`). An administrator isn't offered it,
and its commands refuse an administrator's sign-in and the lock.

- **My patients** is drawn at once from what is kept, then asked of the server when the view opens or **Refresh** is
  pressed. The search takes a name, a date of birth and an MRN, as the web's does: submitted it lists up to 50, and as
  the clinician types, after a 300 ms pause, up to 20, an answer to an earlier search dropped. The web's rules for what
  can be searched are checked in the app first, with the web's words (`rules.rs`, as `PatientSearchCriteria`), so a
  search that can't run never leaves the computer. A patient off the panel is listed "Restricted", and offers only
  **Open in browser**, at their chart in the web app, where emergency access is started. The server's patients API
  now also starts emergency access, opens a chart under it (shown, never kept) and adds or removes a patient from the
  panel, with the web's rules ([Desktop API](apis.md#desktop-api)); this view doesn't use those routes yet.
- **A chart** opens as an inner screen of the view, with **Back to patients** (or **Back to search**): the banner with the
  allergies, then Allergies, Medications, Diagnoses, Vital signs (the newest values as the server formatted and flagged
  them), Clinical notes with their addenda, and Recent visits, in the web chart's words, dates and times on the clinic's
  clock. Sensitive items are left out by the server, and the chart says how many, with **Open in browser**. Drafts and
  recordings stay in **Offline charts**.
- **When no server answers**, the kept copy is shown, labeled: "Offline. Saved copy from …"; with a server it is drawn at
  once, "Saved copy from …. Checking…", then "Up to date.". A chart never opened says "Not on this computer. Connect to
  open this chart." Offline, a search filters the kept panel list, "Showing your saved patients only."
- **Which answer is kept:** one from the clinic's own copy (`onprem`), always, even after a restore. One from the
  cloud's copy, which can lag, only when it names a database position (`copy.position`) at or past the one the kept
  copy was answered at: the clinic's server names the newest change its answer could hold, the cloud's the oldest its
  answer must hold, so a cloud answer at or past the kept position holds everything the kept copy does. Otherwise the
  kept copy stays and the app says it is newer. The watermark is kept but decides nothing, since two answers with
  different data can carry the same one. With a server too old to name a position, a cloud answer replaces only a copy
  that has none either; it never replaces one that has one, and the clinic's next answer settles it. A downloaded chart
  keeps the position the download named, when it named one.
- **A refused chart** (no longer on the panel) is removed, its unsent drafts kept, only when the refusal names a copy
  that would replace the kept one by the same rule: the clinic's, or the cloud's at or past the kept position. A
  refusal from a cloud copy that is behind, or one that names no copy, removes nothing: the server's words are shown,
  and the chart and its drafts stay until the clinic's server answers.
- **A refreshed panel** removes the charts kept from opening them whose patient it no longer lists, but not a downloaded
  chart, one with drafts or recordings not yet sent, or one answered at a later position than the list's copy (a
  lagging list may simply not have the patient yet). A list that says more patients are on the panel than it lists
  (the first 100 of a larger panel) removes none.
- **The answer must still be wanted:** a search's results reach the page only if the window is still unlocked and the
  clinician who searched is still the one signed in when the answer arrives.
- **What is kept:** the panel list, whole, and each chart opened. Search results never are, so a patient off the panel
  never enters the store. A chart opened here is kept apart from the downloaded ones (`downloaded = 0` in `charts.rs`):
  **Download my charts** alone decides the Offline charts view's list and what the draft sync sends the server, 25 at
  most. What is kept is filed with the token the request was made with, so a sign-out and another clinician's sign-in
  while it was on its way can't file one clinician's chart under another. The remote wipe deletes the whole database, so
  it covers these too.
- **Read only when asked:** opening the view, opening a chart, a search, or **Refresh**. Never by the background sync
  round, since the server records each patient read: an app left open reads no patient.

## When the 30 days pass offline (the plan's step 20)

A sign-in's session lets the app open its offline copy for 30 days (the sign-in's `offlineAccess`). A computer that
stops reaching any server, a revoked one that is never connected again included, could otherwise keep its charts open
with the password alone. So, Tahseen's ruling 14b: when the 30 days pass, by this computer's clock, the window locks,
as soon as no recording holds it off, and also opens on that lock at start: "Locked. Offline access expired." Only a full sign-in, the password
and the code, opens it, and only once a server can complete one: the password alone is never enough, whether or not a
server can be reached (`lock.rs`, `Why::OfflineEnded`). Nothing is deleted, and the session is kept, so the next server
to answer says what became of it: a revoked one is wiped (below); one merely over is ended, keeping what the
computer holds and its token (below). The commands that read the offline charts already refused them after the 30 days; this
closes a chart that was open when they passed. Setting the computer's clock back delays it, as it delays the 12-hour
lock (the decision log, step 19a); changing the clock needs the computer's administrator.

## The remote wipe (the plan's step 20)

When an administrator revokes an account's desktop sign-ins (`docs/UC11.md`), every server refuses their tokens
saying so (`Ehr-Sign-In: revoked`, `docs/UC8.md`), and the next time the app on each of their computers reaches a
server, by its sync every 10 seconds, a chart download or the lock's check of the password, it deletes everything it
keeps there (`src-tauri/src/wipe.rs`, proposed FR-69), and so does signing out on it while the server says so. Nothing
else leads to it: a plain 401, the 12-hour answer and any other refusal keep what the computer holds, as before.

**In either order** (step 20's final review). A plain 401, the account disabled or its password or authenticator
reset, or the 30 days over, ends the session here but no longer forgets its token: the window locks for a full sign-in,
nothing opens without one (the offline charts, drafts and recordings refuse an ended session), and the token is kept and
presented every 5 minutes and at each start, with nothing sent and nothing brought back applied, so that a revocation
made afterwards still reaches this computer and wipes it. It goes when the person signs out here, or when a new full
sign-in replaces it. A redirect is never followed, so only the servers named can say `revoked`. And only for a sign-in whose lock's record says it was made with
the servers that answered, which the app was started with: a release build has those built in (step 20), and a sign-in
made with others is forgotten at start before anything is sent (step 19a).

In this order, so that a crash at any point leaves nothing readable and the next start, told again, finishes it:

1. The encrypted database, closed first, since Windows can't delete an open file, and SQLite's files beside it: the
   offline charts, drafts and recordings, phrases and changes not sent, and the lock's record with its hash of the
   password.
2. Its key, in the Keychain or Credential Manager. Until then the database was unreadable without it; after, there is
   nothing left to read.
3. The web view's own data (the page keeps nothing there, but it's cleared all the same), and the page itself, loaded
   again, so nothing it showed or had typed in it stays in memory.
4. The kept sign-in, last: until then a start after a crash presents it again and is told again.

The window then shows only: "Deleted. An administrator revoked this computer's sign-in. Unsent drafts and recordings are lost.", with
**Quit SwiftChart**; every command is refused. If something
couldn't be deleted, it says "Not finished." and what, and starting again finishes it. Drafts and recordings not yet
sent are lost, by design: the administrator is told before revoking. One way past it: a clinician who signs in again
with the password and the code before the app's first round reaches a server replaces the revoked sign-in, so nothing
is deleted; only the account's owner can, and for someone leaving the administrator disables the account too, before or
after revoking. Once deleted, every command but the page's view and Quit is refused, any added later included; a second
answer of `revoked` while a wipe is under way leaves that wipe to say what became of it.

## Updates (the plan's step 20)

The app updates itself with Tauri's updater (`src-tauri/src/updates.rs`, Tahseen's 15a, proposed FR-70), from Rust
only: the page has no permission for the updater.

- **Where from:** the servers the build was made for, in order (`docs/UC8.md` has the server's side), after each start
  and every 24 hours, and at once when a server refuses this version as too old.
- **What it takes:** only a release newer than this one, never an older, and only if its signature matches the key built
  into the app (`tauri.conf.json`, `plugins.updater.pubkey`) for the very version announced (`requireSignedVersion`), so
  nobody who can change what a server says can pair a new version number with an older release. The updater checks it
  after downloading and again before installing; a signature that doesn't match installs nothing: "Not installed.
  SwiftChart … couldn't be downloaded, verified or installed." An
  interrupted download fails the same check. The signing key never reaches CI (`docs/desktop-install.md`).
- **When:** it asks, and only while the window is unlocked and nothing is recording: "Update available. SwiftChart ….", with **Download update**
  and **Not now**, which puts it away; a notice that it failed can be put away too. The daily check goes on all the
  same, and offers a release again unless it's the one put away; a check gives up after 30 seconds. Got ready, on macOS
  the checked app replaces this one on disk at once, swapped whole, and runs from the next start; on Windows its
  installer runs at **Restart now**, showing its progress, for this user, and starts the new version (quitting instead
  offers it again at the next start). **Restart now** is refused while recording. A start after an update opens on the lock, as every start with a sign-in kept does, and what
  the app keeps is untouched: the identifier is the same.
- **Below the minimum** a server names (`docs/UC8.md`), the status says the server's words, "Update needed. The
  clinic's server syncs only with SwiftChart … or later. What you save waits on this computer, and the offline charts can
  still be read.", and the app checks for the update at once. The lock and the offline charts work as before.
- **No going back** from inside the app: a bad release is followed by a newer one, or the previous installer run again,
  which keeps what the app holds.

## Test cases

- **TC-UC7-07** (`tests/Ehr.Web.Tests/TestCases/UC7/TC_UC7_07_DesktopUnlock.cs`): the right password unlocks, on the
  on-site app and through the cloud app, and a wrong one is refused, each recorded with the desktop session; an address
  in the request is ignored; with no token it's 401; cut off, the cloud app answers 503; five wrong passwords lock the
  account and its token is then refused with no `Ehr-Sign-In` header; at 12 hours the right password is refused with
  `Ehr-Sign-In: ended`, and nothing is recorded as an unlock.
- **TC-UC7-08** (`src-tauri/src/unlock.rs`): the hash is salted Argon2id with its parameters, never the password, and
  tells the right password from a wrong one; 5 wrong ones wait 15 minutes and 10 take a full sign-in, a right one starts
  the count again, and nothing is deleted; the count and the sign-in's servers survive reopening the store, the server's
  end of the session leaves only the email and the servers, and signing out leaves nothing; a record from before the
  servers were kept names none.
- **TC-UC7-09** (`src-tauri/src/lock.rs`): a kept sign-in starts locked; the warning at 13 idle minutes and the lock at
  15, activity starting them again; a recording holds both off and counts as activity, and a hold the page never ended
  lapses after 5 minutes; time asleep counts, and a clock set back gains nothing; the 12-hour warning shows once and the
  12-hour lock waits for a recording; opened past the 12 hours, the window isn't locked again by the server's word, and
  its next idle lock asks for a full sign-in; the server's word before this computer's clock counts; a session the server
  ends locks for a full sign-in; too many wrong passwords here turn a lock for the password into one for a full sign-in.
- **TC-UC7-10** (`src-tauri/src/sync.rs`, `main.rs`): the password goes only to `/api/desktop/unlock`, with the token; a
  server's no stands and the next isn't asked; a 5xx is passed over; with no server it's checked here; the 12-hour answer
  keeps the session and any other 401 forgets it; past the 12 hours the password alone opens only when no server can
  complete a sign-in, never after "wrong" or "locked out", and never after the server ended the session. From step 19a's
  final review: started with a server the sign-in wasn't made with, one that answers yes to anything, the app forgets the
  kept sign-in and says why, and any password then opens nothing and the stand-in hears nothing, the token least of all
  (`a_server_the_sign_in_wasnt_made_with_never_opens_the_lock_or_gets_the_token`); started with the servers it was made
  with, it starts locked for the password with the sign-in kept; a release build refuses a plain-HTTP server.
- **TC-UC7-11** (`src-tauri/src/unlock.rs`): the hash takes under a second, and CI's macOS and Windows runners print how
  long.
- **TC-UC7-12** (`src-tauri/src/sync.rs`, `wipe.rs`, `main.rs`): only the remote wipe's marker leads to the wipe: a
  round answered with it keeps the session to be deleted last, says so and sends nothing more, as a chart download and
  the lock's check do; beside it a plain 401 ends the session, keeping its token, the 12-hour marker keeps it, and a
  426 is a problem like any other; the wipe deletes the database's files after closing it, then its key, and a second run finds nothing
  and is fine; and it runs only for a sign-in whose lock's record names the servers the app has, never with no record
  or other servers.
- **TC-UC7-13** (`src-tauri/src/lock.rs`, `main.rs`): when the 30 days pass the window locks for a full sign-in only,
  once a recording ends, and a lock for the password asks for one; a kept sign-in started past them opens on that lock
  with its session and the lock's record kept; signed out, there's nothing to lock. The full sign-in with no server to
  complete it opens nothing then (TC-UC7-10's test of the lock's choice).
- **TC-UC7-14** (`src-tauri/src/updates.rs`): an update is shown only while the window is unlocked and nothing is
  recording, and "Not now" puts an offer away until the next start, while one being got ready, ready or failed still
  shows; each built-in server is asked at its own address. The updater's own checks of the signature and the version
  aren't run by a test here: the hands-on check's step for a bad signature is.
- **The download's time** (`charts.rs`, `a_download_records_when_it_was_made`): a download records when it was made and
  the clinic's time zone, for that clinician only, and the next one moves it on.
