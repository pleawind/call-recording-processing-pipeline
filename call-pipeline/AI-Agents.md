# AI Usage Log

We expect you to use AI tools. This file shows us how.

## Tools

- **Claude Code (Claude Opus) in VS Code**: used as a pair programmer. I asked it to explain each step
  before giving code; I typed/pasted every file myself and ran every command that changed the system.
  The AI also ran read-only checks and the Groq repeat test, with my approval.

## Log

### Reading the requirements and the CRM mock

- **Prompt (summary):** "Read README, crm-mock/README.md, server.py and manifest.json. What will break
  a naive implementation?"
- **What the AI produced:** A list of risks from the mock's source: 429 shared across all workers,
  500s that happen before any write, 8 s slow responses, and responses dropped *after* a booking is
  committed. It also noticed that a 409 is stored under the idempotency key, and that `rec_021.wav`
  is byte-identical to `rec_001.wav` while `rec_020.wav` is only 2 KB.
- **What I kept:** All of it. I checked the claims myself against `server.py` and with file hashes.
- **What I changed or rejected, and why:** My original plan said .NET 8 and Postgres 18. I switched to
  .NET 10 (already installed, LTS) and Postgres 17 (18 changed the data directory layout).

### Solution skeleton and docker compose

- **Prompt (summary):** "Set up the solution: Core / Infrastructure / Worker / Api / Cli / Tests,
  Postgres + crm-mock in docker compose."
- **What the AI produced:** `dotnet` commands, project references, `docker-compose.yml` with health checks.
- **What I kept:** Project layout and one-way dependencies; Dapper over EF Core (I want to see the
  exact SQL for `SET LOCAL` and `FOR UPDATE SKIP LOCKED`).
- **Where the AI was wrong, and how I noticed:** The command
  `dotnet sln add (Get-ChildItem -Recurse -Filter *.csproj)` silently added nothing on Windows
  PowerShell 5.1, which passes only file names, not full paths. `dotnet build` warned
  "Unable to find a project to restore"; the fix was `.FullName`.
- **My own mistake:** I committed before updating `.gitignore`, so `obj/` was tracked (with local
  paths in it). I fixed it before pushing.

### Schema and row-level security

- **Prompt (summary):** "Design the schema for multiple tenants so that isolation is hard to break by mistake."
- **What the AI produced:** Separate `callpipeline_app` role (the compose superuser bypasses RLS), policies on
  `current_setting('app.tenant_id', true)` that fail closed, composite keys `(tenant_id, id)`,
  no DELETE grant.
- **What I kept:** All of it, after checking each claim by hand in psql as `callpipeline_app`: writes without
  a tenant fail, reads without a tenant return 0 rows, the setting is gone after COMMIT, DELETE is denied.

### Tenant isolation tests

- **Prompt (summary):** "Turn the manual psql checks into tests that run with one command."
- **What the AI produced:** xUnit + Testcontainers tests against a real Postgres 17 built from the
  same `db/init` scripts, connecting as `callpipeline_app`.
- **How I checked the tests themselves:** I commented out the RLS block for `complaints` and ran the
  tests. `Every_table_has_row_level_security_forced` failed and named `complaints`; the other 8 passed,
  which showed why a schema-wide test is needed. I then restored the block.
- **Where the AI was wrong, and how I noticed:** After a fix, the obsolete-constructor warning seemed
  to be gone. In fact the file was unchanged and the project had not been rebuilt (warnings only appear
  on compile). Checking the file on disk showed it.

### Ingest command

- **Prompt (summary):** "Read manifest.json and queue every recording; safe to run twice."
- **What the AI produced:** `ON CONFLICT DO NOTHING` ingest, one transaction per tenant, SHA-256 per
  file, missing files reported with exit code 1, tests for re-running and missing audio.
- **What I kept:** All of it. Running it twice gives "21 newly queued" then "0 newly queued", and the
  hash query shows `rec_001` and `rec_021` as duplicates.
- **Problem found while running it:** "password authentication failed" was not a code bug: a Postgres
  service installed on my Windows machine was listening on 5432. I found it with
  `Get-NetTCPConnection -LocalPort 5432` and moved the compose host port to 5433, since another user's
  machine could have the same issue.

### Reviewing the work so far against the requirements

- **Prompt (summary):** "Read the README again, fully. Apart from what we haven't built yet, is anything
  we built missing or wrong?"
- **What the AI produced:** One real gap: `ingest` skipped a recording whose audio file was missing and
  only printed a warning. The recording had no row, so it had no visible status, which breaks "never
  silently skipped" and "visible status at every moment". The AI had designed it that way itself the
  day before, and its test only checked that the id was printed.
- **What I changed:** A missing file is now stored as `failed` at `transcribe` with the reason, so it
  shows up and can be reprocessed. The test now checks the stored status, not the console output.

### Queue and worker

- **Prompt (summary):** "Build the queue: claim with SKIP LOCKED, lease and heartbeat, retry with backoff,
  failed state. Test it with fake steps before adding real ones."
- **What the AI produced:** A `SECURITY DEFINER` claim function (the one cross-tenant path, returns ids
  only), lease-guarded updates (`locked_by = @workerId`), a job runner that does external work outside
  the transaction and stores the result together with the step change, and tests for concurrent claims,
  lease expiry, retry, giving up, permanent errors and a late result after a takeover.
- **Where the AI was wrong, and how I noticed:** `Pipeline.cs` called `IndexOf` on an
  `IReadOnlyList<string>`, which has no such method; the IDE showed CS1929 before I built.
- **How I checked it end to end:** Ran the real worker on the 21 ingested recordings with placeholder
  steps: every recording was claimed once and ended `failed` with the reason, none skipped.

### Checking my process against my own plan

- **What happened:** My written plan said to fill this file as I go. The AI read only the first part of
  the plan and did not bring it up; I noticed after three steps and asked for it. Since then, every
  step ends with a log entry in the same commit as the code.

### Speech-to-text and reprocess

- **Prompt (summary):** "Add the transcribe step with ElevenLabs. Classify errors into retryable and
  permanent. Then run it on the real recordings."
- **What the AI produced:** `ISpeechToText` + `ElevenLabsTranscriber`, `TranscribeStep`, tests with a stub
  HTTP handler (no real API calls in tests), and, when it became necessary, the `reprocess` command.
- **What I changed:** I first named the class generically to allow switching provider. After discussing it
  I kept a provider-named class behind the generic interface, which is where the flexibility actually is.
- **What went wrong, and how I noticed:**
  - I put the API key into `.env.example` instead of `.env`; a check before committing caught it.
  - A one-off command from the AI, run a second time, emptied `.env`. I had to create a new key. The AI had
    not marked the command as one-off.
  - The first real run failed all 21 recordings with "audio file not found": `dotnet run` starts the worker
    in its project folder. Nothing was lost; this is why I wrote `reprocess` early.
  - Windows PowerShell 5.1 read the UTF-8 `.env` as ANSI and broke the path (`Masaüstü`). Fixed with
    `-Encoding UTF8`.
  - I stopped workers in the middle of an STT call; after the lease expired, a new worker took the
    recordings over. This was the first real check of the kill scenario.
- **Result:** 20 of 21 recordings transcribed; `rec_020` failed with `audio_too_short` and is visible.

### PII masking

- **Prompt (summary):** "Mask personal data before anything else reads the transcript. Look at what the
  real transcripts contain first."
- **What the AI produced:** `PiiMasker` (checksum-validated numbers, a first-name list, title rule),
  `MaskStep` (stores masked text, clears raw text, stores counts), and table-driven tests.
- **What went wrong, and how I noticed:** The first name regex matched a capitalised word together with
  the words after it and only then checked the list. "Ben Ece" and "Bunu Kerem'e" were left unmasked,
  because "Ben" and "Bunu" are not names and the real name was swallowed by the same match. My tests
  failed on exactly these two cases; the fix checks single words first, then extends to surnames.
- **How I checked the real output:** Listed every capitalised word left in all masked transcripts. The
  only suspicious one, `Yılmaz`, turned out to be part of company names.
- **Result:** 20 recordings masked, raw text cleared, 47 tests passing.

### Extraction of meetings and complaints

- **Prompt (summary):** "Extract meeting requests and complaints with an LLM. The model only says what was
  asked; times are resolved relative to the call time; slot choice stays in code."
- **What the AI produced:** `GroqCallAnalyzer` (JSON output, same error classification as STT),
  `RequestedTime` (local time to absolute, rejects impossible times), `ExtractStep` (upserts that never
  overwrite rows already sent to the CRM), and tests with a stub HTTP handler.
- **What went wrong, and how I noticed:**
  - The first real run hit Groq's per-minute token limit; every 429 used up an attempt, so recordings would
    have failed for no reason. Added `Retry-After` handling where rate limits do not count as attempts,
    with a test. Visible in the logs: the attempt number stays the same while waiting.
  - I put the Groq client and its interface in `CallPipeline.Core`; it compiled because of the namespace, but
    Core must stay free of HTTP. Moved to Infrastructure.
- **How I checked the output:** Compared all 20 results with the transcripts; listed calls with neither a
  meeting nor a complaint and read them.
- **Result:** 9 meeting requests (4 without a usable time, so follow-up), 10 complaints, 63 tests passing.

### Slot selection

- **Prompt (summary):** "Write the slot choice as deterministic code with many unit tests; use the real calls
  as test cases."
- **What the AI produced:** `SlotSelector` and 13 tests: free and taken exact times, after hours, weekend,
  between slots, windows (free, partly taken, full, not fitting), no time, slots before the call, unordered input.
- **What I checked:** Each real request against the mock's calendar by hand (e.g. "Saturday 16:00" and
  "Friday 18:00" both become Monday 10:00), and that a full window leads to follow-up, not another time.
- **Result:** 76 tests passing.

### CRM client

- **Prompt (summary):** "Read the CRM mock's code, not only its README, and design for every failure mode."
- **What the AI produced:** `CrmClient` (hash-based idempotency keys, error classification), `CrmStep`
  (reconcile by `call_id`, choose slot, retry on 409), a fake CRM in the tests that follows the mock's rules.
- **What reading the mock's code changed:** 409 answers are stored under the idempotency key, and a
  dropped response happens after the write. Together these meant the idempotency key alone would still
  allow a duplicate booking after a lost response; reconciliation with `GET /bookings` was added for that.
- **What went wrong:** On the first run the worker would not start: I had kept the placeholder loop, so
  two handlers were registered for `crm`. The runner refuses duplicate handlers at startup, which made
  the mistake obvious.
- **How I checked the output:** Listed all CRM records and checked for repeated `call_id`s and slots, and
  compared every booked slot with the calendar's pre-booked slots by hand.
- **Result:** 20 recordings done under `CHAOS=1`, no duplicates, 83 tests passing.

### API and second tenant

- **Prompt (summary):** "Minimal API where the caller acts as one tenant via an API key; isolation must stay
  in the database, not in the endpoints."
- **What the AI produced:** hashed API keys with a narrow lookup function, four endpoints without tenant
  filters, `status` and `api-key` CLI commands, API-level isolation tests with `WebApplicationFactory`, and
  the `nova` seed.
- **What I changed:** The plan named the second tenant `acme`; it was renamed to `nova` because the tests
  already use `acme`.
- **What went wrong:** A missing `using Dapper;` in the CLI (compile error); my first manual `curl` calls
  used the placeholders literally and hit something other than the API.
- **How I checked it:** Called the running API with both tenants' keys: same id `rec_001` returns different
  data per tenant, another tenant's recording is 404, no key is 401.
- **Result:** 87 tests passing.

### Docker compose for the whole system

- **Prompt (summary):** "Make the whole system start with one docker compose command; workers must scale."
- **What the AI produced:** a multi-stage Dockerfile for all three programs, `.dockerignore`, compose services
  for ingest, worker and API.
- **What went wrong:** Every container logged `libgssapi_krb5.so.2: cannot open shared object file`. Not
  fatal (the worker kept working), but it looks like a failure to anyone reading the logs; fixed in the image.
- **How I checked it:** `docker compose up --build --scale worker=3`: ingest exited 0 (21 already known),
  three workers started with distinct ids, the API answered from the container.

### Build warning and SonarQube review

- **Build warning:** CS0162 showed that the DUPLICATE AUDIO loop came after a `return`, so it never printed.
  Review of the same method found that "already known" subtracted missing files twice.
- **SonarQube:** Of 37 findings, none was a bug. I fixed 8: stack traces in failure logs, nested ternaries,
  empty catches explained, `RunAsync`. I left 29 on purpose. S1144 was a false positive: removing the `init`
  setters on `CrmWork` would break Dapper's mapping.

### Repeat runs of the extraction

Extraction was less stable than one run showed. At temperature 0, rec_004 lost its time and rec_019 became
a meeting in a later run, so my earlier 20/20 was one sample. The AI reran both five times at my request per prompt change: the
first change fixed rec_019 (5/5) but left rec_004 at 3/5; a second sentence brought it to 5/5. Both failures ended in follow-up, not a wrong booking, but a wrong time from the model would still book
the wrong slot.

### Failure checks and a clean clone

- **Killed worker:** Its recordings were taken over after the lease expired, with no duplicates.
- **Broken key:** I fixed it too early the first time, so retries recovered and nothing reached `failed`.
  I repeated it on `rec_020`: 5 attempts, `failed` with 401, then `reprocess` resumed at `transcribe`.
- **Clean stop:** Listing this as not done showed the fix was small, so workers now hand the job back at once.
- **Clean clone:** A fresh clone ended with 20 done, `rec_020` failed, 5 bookings, 9 complaints, no duplicates.

---

## Reflection

- **Where did AI save you the most time?** AI wrote most of the code; I applied every change by hand and
  asked why until I could explain it. The biggest saving was reading: it went through the CRM mock source
  with me and found details that shaped the design, such as a lost response leading to a double booking.
  It also saved hours on tests and on setup problems in PowerShell. This was my first project using Docker:
  I knew what it was for but had never used it, so learning it took some time. AI helped most here, by
  explaining each error instead of only fixing it.
- **Where would you not trust it without checking?** Anything it reports as finished. It called extraction
  20/20 after one run, and a later run showed that was one sample. Tests caught its name-masking bug, and a
  build warning caught a loop that never ran. It gave me a command that failed silently in PowerShell, and
  a Sonar suggestion would have broken Dapper's mapping if applied blindly. I also would not let it act
  outside the code: it pushed a commit on its own once, so from then on I made every commit and push myself.
- **What I would do differently:** Repeat LLM checks from the start instead of trusting a single run, and
  keep a list of expected results per call, so a change in behaviour shows up at once.