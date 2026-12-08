# Decisions

### Tenant isolation: Postgres row-level security with a non-superuser app role

- **Context:** One tenant's data must never be visible to another, and this must be hard to break by
  mistake: a forgotten `WHERE tenant_id = ...` in one query should not leak data.
- **Options considered:** A) `WHERE tenant_id` filters in application code; B) schema or database per
  tenant; C) one schema, every table carries `tenant_id`, enforced by row-level security (RLS).
- **Chosen:** C.
- **Why:** The database enforces isolation, not every query. The policy compares `tenant_id` with
  `current_setting('app.tenant_id', true)`; when the setting is missing the comparison matches nothing,
  so a mistake returns no rows instead of all rows (fail closed). The application connects as
  `callpipeline_app` (`NOSUPERUSER NOBYPASSRLS`), because the compose superuser bypasses RLS. Tables also use
  `FORCE ROW LEVEL SECURITY`. The tenant is set with `set_config(..., true)` (= `SET LOCAL`), so it ends
  with the transaction and cannot leak to the next user of a pooled connection. All access goes
  through one method, `Database.InTenantAsync`.
- **Cost / trade-off:** Every tenant data access needs a transaction; cross-tenant work (the worker
  picking the next job from any tenant) needs a deliberate, narrow exception. Tests must run against a
  real Postgres.
- **What would make you change it:** Tenants with strict data residency or very different sizes would
  justify a database per tenant.
- **How it is verified:** `TenantIsolationTests` (reads, explicit cross-tenant filters, inserts, updates,
  no tenant, pooled connection without reset, no DELETE, role attributes, and a check that every table
  has RLS forced, so a new table without RLS fails the build).

### Keys include the tenant

- **Context:** Recording ids such as `rec_001` come from each company and are not globally unique.
- **Options considered:** A) global surrogate ids; B) composite keys `(tenant_id, id)`.
- **Chosen:** B. Child tables reference `(tenant_id, recording_id)`.
- **Why:** Two tenants can both have `rec_001`, and a transcript, meeting or complaint cannot point at
  another tenant's recording: the foreign key itself forbids it. `meetings` and `complaints` use
  `(tenant_id, recording_id)` as primary key, so a call can have at most one of each, which is the first
  guard against duplicates.
- **Cost / trade-off:** Wider keys and joins.
- **What would make you change it:** A call that can legitimately contain several meeting requests.

### The application cannot delete

- **Context:** No recording may ever be lost.
- **Chosen:** `callpipeline_app` gets `SELECT, INSERT, UPDATE`, no `DELETE`.
- **Why:** Losing a recording through a bug becomes impossible at the permission level, not only by
  convention.
- **Cost / trade-off:** Data retention and erasure requests (e.g. GDPR/KVKK deletion) need a separate,
  privileged path, which is not built.

### Queue: a Postgres table, not a message broker

- **Context:** Recordings are processed by several workers; a killed worker must not lose a job, and two
  workers must not process the same recording.
- **Options considered:** A) RabbitMQ / Redis / SQS; B) the `recordings` table itself as the queue,
  claimed with `FOR UPDATE SKIP LOCKED` and a lease (`locked_until`).
- **Chosen:** B.
- **Why:** The job state and the step result are written in the same transaction, so there is no window
  where one is saved and the other is lost. Every recording's status, step and last error are always
  visible with a query. One less service to run.
- **Cost / trade-off:** Polling instead of push; throughput limited by Postgres, which is far above what
  this workload needs.
- **What would make you change it:** Much higher volume or fan-out to other consumers.

### Data access with Dapper, not EF Core

- **Context:** Correctness depends on exact SQL: `set_config`, `FOR UPDATE SKIP LOCKED`, `ON CONFLICT`.
- **Options considered:** EF Core, Dapper.
- **Chosen:** Dapper.
- **Why:** The SQL that runs is the SQL in the code, which makes the locking and tenant logic easy to
  review and defend.
- **Cost / trade-off:** No migrations tool and more hand-written mapping. The schema lives in `db/init`
  and is applied on an empty volume.

### Raw transcripts are not kept

- **Context:** Transcripts contain personal data; only masked text is needed after masking.
- **Options considered:** A) keep raw text; B) keep it encrypted; C) keep it only until masking succeeds.
- **Chosen:** C. `raw_text` is cleared in the same transaction that stores `masked_text`.
- **Why:** If masking fails, the raw text is still there to retry from the masking step; once it
  succeeds, the least personal data is stored.
- **Cost / trade-off:** Improving the masking later cannot be re-applied to old calls without
  transcribing them again.

### Ingest is idempotent and never resets progress

- **Context:** `ingest` may be run more than once (by us or by anyone running it).
- **Chosen:** `INSERT ... ON CONFLICT (tenant_id, id) DO NOTHING`, one transaction per tenant.
- **Why:** Re-running cannot duplicate a recording or put a finished one back to `pending`, which would
  process it again. A recording whose audio file is missing is still stored, as `failed`
  at the `transcribe` step with the reason, so it is visible and can be reprocessed once the file
  exists; the command also lists it and exits with code 1.
  A recording whose tenant is not in the manifest stops the ingest before anything is
  written.
- **Cost / trade-off:** Changing a recording's metadata in the manifest after ingest has no effect.

### Local defaults in docker compose

- **Context:** The app must start with one command on a clean machine, and secrets must not be committed.
- **Chosen:** Passwords come from `.env` (ignored by git); when it is missing, compose uses development
  defaults. The Postgres host port defaults to 5433.
- **Why:** One command works without setup. 5433 because a Postgres installed on the host often holds
  5432; this happened on my machine and connections silently went to the wrong server.
- **Cost / trade-off:** The development passwords are public; they are only for local runs.

### Claiming jobs across tenants: one narrow SECURITY DEFINER function

- **Context:** A worker must pick the next job from any tenant, but the app role can see no row until a
  tenant is set.
- **Options considered:** A) a worker role with `BYPASSRLS`; B) a `SECURITY DEFINER` function that only
  claims and returns identifiers.
- **Chosen:** B, `claim_next_recording`.
- **Why:** It returns `(tenant_id, id, step, attempts)` and no data; everything the worker reads or writes
  afterwards goes through RLS for that tenant. It uses `FOR UPDATE SKIP LOCKED`, so parallel workers never
  get the same recording, and reclaims `processing` rows whose lease has expired (a killed worker).
  `search_path` is pinned and `EXECUTE` is revoked from `PUBLIC`.
- **Cost / trade-off:** One function runs with owner rights, so it has to stay small and reviewed.

### Retries, leases and failure

- **Context:** Third-party steps fail; workers can be killed; a recording must never be dropped.
- **Chosen:** Each step is retried up to 5 times with exponential backoff and jitter, then the recording
  becomes `failed` with its step and error. Errors that retrying cannot fix (missing file, the STT service
  rejecting the audio) fail at once. A lease of 2 minutes is extended every ~40 s while a step runs.
  Every update checks `locked_by`, so a worker that lost its lease cannot store a late result.
  External calls run outside the database transaction; the result and the step change are stored together.
  `reprocess <tenant> [recording]` puts failed recordings back at their failed step.
- **Why:** Short outages are absorbed; a broken key ends in a visible failure instead of an endless loop,
  and is fixed with one command without repeating finished steps.
- **Cost / trade-off:** A permanently broken key costs ~1–2 minutes of retries per recording before it fails.
- **Clean stop:** Workers hand the job back at once; only a crash waits for the lease to expire.

### Speech-to-text: ElevenLabs Scribe

- **Context:** Turkish phone calls, ~55 minutes in total, free tier only.
- **Options considered:** ElevenLabs Scribe; Groq Whisper large-v3; faster-whisper locally.
- **Chosen:** ElevenLabs Scribe (`scribe_v1`), behind an `ISpeechToText` interface.
- **Why:** The repo's `.env.example` already asks for `ELEVENLABS_API_KEY`, so users need no extra
  setup; good Turkish accuracy. A local model would make the Docker image large and slow on a laptop CPU.
  Switching provider means one new class and one line in `Program.cs`.
- **Cost / trade-off:** Depends on a third party and its free quota; audio leaves our system.
- **Key hygiene:** The key used in development is restricted to speech-to-text, expires, and is disabled
  automatically if it leaks. It only lives in `.env`.

### A call with no usable audio fails visibly

- **Context:** `rec_020.wav` is 2 KB (~0.06 s). ElevenLabs answers `400 audio_too_short`.
- **Options considered:** A) treat it as an empty call and finish as `done`; B) fail it with the reason.
- **Chosen:** B.
- **Why:** "Done with no actions" would hide a broken recording. As `failed` at `transcribe` with
  "Audio is too short", someone can see it and check the source. Reprocessing it alone will not help.

### Masking personal data: checksums for numbers, a name list for names, no LLM

- **Context:** Transcripts must be stored without personal data. In this dataset no phone, ID, card or
  IBAN numbers appear; e-mails and names do ("Ben Ece", "Kerem Bey", "Mert Can Yılmaz").
- **Options considered:** A) regex only; B) regex for numbers + an LLM to find names; C) regex with
  checksum validation for numbers + a list of Turkish first names and titles for names.
- **Chosen:** C. E-mail, IBAN (mod-97), card (Luhn), TCKN (official checksum) and phone are masked first;
  then every known first name, up to two capitalised words after it (surnames), and any capitalised word
  before a title (`Bey`, `Hanım`). Tags: `[EMAIL]`, `[IBAN]`, `[CARD]`, `[ID_NUMBER]`, `[PHONE]`, `[NAME]`.
  Per-recording counts are stored in `transcripts.pii_counts`.
- **Why:** Checksums keep dates, times and order numbers readable. Masking is deterministic, testable,
  free and fast, and personal data is not sent to another service just to find personal data.
- **Cost / trade-off:** A name that is not in the list and has no title stays visible. Words that are also
  common words (`Deniz`, `Umut`, `Yıldız`) are left out on purpose, so those names are missed. Company
  names built from a surname ("Yılmaz Otomotiv") are not masked.
- **What would make you change it:** Free-form names from many cultures: then an NER model or an LLM pass
  on top of the list.
- **How it is verified:** `PiiMaskerTests` (valid and invalid checksums, names with suffixes, titles,
  full names), and a query over all masked transcripts listing every remaining capitalised word.

### Extraction: the LLM reports what was asked, code decides the time

- **Context:** Calls ask for meetings in natural Turkish ("yarın saat 3", "Pazartesi 12-1 civarı") and some
  contain complaints. The booked slot must be right.
- **Options considered:** A) let the LLM pick the slot; B) the LLM extracts the request, code resolves and
  checks it, and a separate deterministic function picks the slot.
- **Chosen:** B. The model (Groq, `temperature 0`, JSON output) gets the masked transcript and the call time
  in Istanbul with its weekday, and returns the quoted request, local start/end and a one-sentence English
  complaint summary. `RequestedTime` turns local times into absolute ones and drops times that cannot be
  right (unparseable, before the call, end before start): such meetings end as `needs_follow_up`.
  Results go straight to `meetings` and `complaints` (`pending`); there is no separate extractions table.
- **Why:** Slot choice is tested with unit tests, not trusted to a model. A wrong model answer leads to a
  follow-up, never a wrong booking. Only masked text leaves the system.
- **Cost / trade-off:** Extraction quality depends on the model; one model call per recording.
- **How it is verified:** `RequestedTimeTests`, `GroqCallAnalyzerTests`, and a manual check of all 20 real results against their transcripts (e.g. rec_010 asks for "today 10:00" at 11:31 and later says the request is not final: follow-up is the right outcome). Repeat runs later showed answers can change; check Not done.

### Rate limits wait, they do not use up attempts

- **Context:** The first real run hit Groq's free limit (8,000 tokens per minute). Each 429 used one of the
  five attempts, so healthy recordings were heading to `failed`.
- **Chosen:** A 429 throws `RateLimitedException` with the service's `Retry-After`. The recording goes back
  to `pending` for that long and the attempt is not counted. Other errors still count.
- **Why:** A rate limit says "wait", not "this recording is broken". The CRM also rate-limits.
- **Cost / trade-off:** When a daily quota runs out, recordings wait (as `pending`, with the 429 in
  `last_error`) instead of failing.

### Slot choice is a pure function

- **Context:** Choosing the right slot is graded on its own. Customers give exact times, windows, or none.
- **Chosen:** `SlotSelector.Choose(request, freeSlots, callTime)`, no I/O. No time: follow-up. A window: the
  earliest free slot that fits inside it, otherwise follow-up. An exact time: that slot if free, otherwise
  the earliest free slot after it. Never a slot that starts before the call. When the CRM answers 409 (slot
  taken meanwhile), the step removes that slot and chooses again.
- **Why:** A window is the customer's own constraint, so nothing outside it is booked. For an exact time, the
  next free slot is the closest thing to what was asked. A slot starting before the requested time
  (15:00 for "15:30") is skipped, because the customer may not be there yet.
- **Cost / trade-off:** "The next free slot" has no upper limit; with the mock's two-week calendar this is
  acceptable, but a real system would cap it (e.g. a week) and follow up beyond that.
- **How it is verified:** `SlotSelectorTests` (13 cases, built from the real calls and the mock's calendar).

### CRM writes: idempotency keys plus reconciliation

- **Context:** The CRM is rate-limited (2 requests/s, shared by all workers), returns 500s, is sometimes
  slow, and sometimes writes and then drops the connection. A meeting or complaint must reach it exactly once.
- **Options considered:** A) send and hope; B) Idempotency-Key only; C) Idempotency-Key plus checking what
  the CRM already holds before writing.
- **Chosen:** C.
  - `call_id` is `tenant/recording` (recording ids repeat across tenants; the CRM is shared).
  - The Idempotency-Key is a hash of the request body: the same request replays the stored answer, a
    different request (another slot) is a new one. The mock stores 409s under the key too, so a new slot
    must have a new key.
  - Before booking, the step looks for a booking with its `call_id` (`GET /bookings`, not affected by
    chaos) and adopts it. Same for complaints.
  - Booking: `SlotSelector` picks a slot; on 409 the slot is dropped and the choice repeats; with no slot
    left the meeting becomes `needs_follow_up`.
  - 429 waits for `Retry-After` without using an attempt; 500, timeouts and dropped connections are
    retried; 400 and 422 fail at once. Rows that are `booked` or `sent` are never sent again.
- **Why the key alone is not enough:** after a lost response the retry reads the calendar again, sees its
  own slot as taken, picks the next one, and with a new key would create a second booking. Checking
  `call_id` first closes this.
- **Remaining risk:** two workers on the same recording at the same moment (only after a lost lease) could
  both see "no booking yet". Both then choose the same slot (the choice is deterministic), send the same
  request with the same key, and the CRM creates one booking.
- **How it is verified:** `CrmStepTests` (lost response for bookings and complaints, slot taken meanwhile,
  full window, no resend), and a run of all recordings with `CHAOS=1`: 5 bookings, 9 complaints (rec_021 is a copy of rec_001, so it is not sent), no
  duplicate `call_id` or slot. That run hit 429s and 500s; it did not happen to hit a lost response, which
  is why the tests cover it.

### The same audio twice is one call

- **Context:** `rec_021` and `rec_001` have byte-identical audio (same SHA-256). Processed separately, the
  CRM got the same complaint twice.
- **Chosen:** At ingest, a recording whose audio hash already exists in the same tenant is stored as `done`
  with `duplicate_of` set, and is not processed. `ingest` lists it.
- **Why:** Nothing is lost (the row and its reason are visible), and nothing is sent twice. No STT or LLM
  cost is spent on a copy.
- **Cost / trade-off:** Only exact copies are caught; the same call recorded twice (different bytes) is not.
  Across tenants, the same file is not treated as a duplicate, on purpose.

### API: one tenant per API key, isolation left to RLS

- **Context:** A caller acts as one tenant. The API must not become the place where isolation can break.
- **Chosen:** `X-Api-Key` identifies the tenant. Only a SHA-256 hash of the key is stored
  (`tenants.api_key_hash`); keys are 256 random bits, so a slow password hash is not needed. Before a tenant
  is known RLS hides every row, so the lookup is a narrow `SECURITY DEFINER` function
  (`tenant_for_api_key`) that returns only the tenant id. The endpoints' queries have **no tenant filter**:
  RLS limits them to the caller's tenant. Another tenant's recording returns 404, the same as a missing one.
  Keys are issued with the CLI's `api-key` command, printed once; issuing a new one replaces the old one.
- **Why:** A forgotten `WHERE` cannot leak data, because there is no `WHERE` to forget. Storing only hashes
  means a database dump does not reveal working keys.
- **Cost / trade-off:** No key expiry, scopes or rate limiting; one key per tenant.
- **How it is verified:** `ApiTests` (own data visible, another tenant's recording 404 and absent from the
  list, missing or unknown key 401), plus `TenantIsolationTests` at the database level.

### A second tenant with seed data

- **Context:** The requirements ask for at least one more tenant with test data.
- **Chosen:** `nova` (Nova Sigorta), seeded by `db/init/06-seed-nova.sql` with two processed calls, masked
  transcripts and one follow-up meeting. Its recording ids (`rec_001`, `rec_002`) overlap with `callpipeline`'s on
  purpose. Its calls are already `done`, so workers never pick them up and nothing is sent to the CRM.
- **Why not `acme`:** the tests create `acme` themselves; a seeded `acme` would collide with them.

### Running it: one image, compose services per role

- **Chosen:** One Dockerfile builds the worker, API and CLI into one image; compose runs `ingest` (queues the
  manifest, exits), `worker` (scalable with `--scale worker=N`) and `api` next to Postgres and the CRM mock.
  Audio and the manifest are mounted read-only, not copied into the image. Containers run as the image's
  non-root user.
- **Why:** One `docker compose up` on a clean machine. Workers poll the queue, so they do not wait for ingest:
  if ingest exits non-zero (a missing audio file), processing still runs and the missing file is visible as
  `failed`.
- **Secrets:** Keys are passed to the worker one by one from `.env`, not with `env_file`, so a container gets
  only what it needs (and the local `CALLPIPELINE_DB`, which points at the host, does not leak in). `.dockerignore`
  keeps `.env` out of the build context, so a key can never end up in an image.
- **Found while running:** Npgsql loads the Kerberos library on connect and every container logged an error
  without it; the runtime image installs `libgssapi-krb5-2`.

### Swagger stays on in every environment

- **Context:** The API should be easy to try, and compose runs it as `Production`.
- **Options considered:** Development only; always on; no Swagger.
- **Chosen:** Always on, with `X-Api-Key` under Authorize.
- **Why:** A development-only check would hide it from anyone running compose. It only describes the
  endpoints; data still needs a valid key.
- **Cost / trade-off:** The API's shape is public to anyone who can reach it.
- **What would make you change it:** A real deployment: turn it off or put it behind auth.

---

## Assumptions

- `recorded_at` in the manifest is when the call took place; relative times in a call ("tomorrow
  afternoon") are resolved from it, in `Europe/Istanbul`.
- Recording ids are unique within a tenant, not across tenants.
- The manifest and the audio files are provided by an operator and are trusted input; `ingest` is an
  operator command, not an API.
- A caller who asks for a meeting but gives no day or time has said nothing a slot can match, so the
  request becomes `needs_follow_up` instead of an arbitrary booking.

## Not done (and why)

- **Extraction is not fully deterministic.** The same transcript can give different answers at temperature 0.
  I repeated only the two calls that changed between runs (5 times each), not the whole dataset. Asking
  several times and voting would multiply the time under Groq's rate limit. A missed time ends in
  `needs_follow_up`, not a wrong booking. A wrong but plausible time would still be booked.
- **Slots go first come, first served.** With parallel workers, processing order decides who gets a slot
  when several calls want the same time. Booking in call order would mean running the CRM step one at a
  time, and the requirements set no priority between calls.
- **Names are masked from a list.** A name that is not on the list stays in the transcript. An LLM would
  send unmasked text to a third party, and a local NER model would add a heavy dependency.
