# CallPipeline: Call Recordings

A multi-tenant pipeline that transcribes Turkish call-center recordings, masks personal data, and sends
meeting requests and complaints to a CRM. Recordings move through a Postgres-backed queue with workers,
so a call is never lost: every recording has a visible status, failed steps are retried, and a single
command reprocesses failures from the step they failed at, without creating duplicates in the CRM.
Tenant isolation is enforced with Postgres Row Level Security.

All people and calls in the dataset are fictional.

## How to run

Requires Docker, an ElevenLabs API key and a Groq API key. The tests also need the .NET 10 SDK.

```bash
cp .env.example .env    # then set ELEVENLABS_API_KEY and GROQ_API_KEY
docker compose up -d --build --scale worker=3
```

This starts Postgres, the CRM mock (`CHAOS=1`), the API on port 8000 and three workers, and ingests
`manifest.json`. The whole dataset takes about 5-10 minutes; Groq's free-tier limit is the slow part.
For another number of workers, change `--scale worker=N`.

Watch the progress:

```bash
docker compose run --rm ingest dotnet cli/CallPipeline.Cli.dll status callpipeline
```

Expected final output:

```text
rec_001    done       done        0
...
rec_019    done       done        0
rec_020    failed     transcribe  1  transcribe: ElevenLabs returned 400: {"detail":{"type":"validation_error","code":"audio_to
rec_021    done       done        0  duplicate of rec_001
done: 20, failed: 1
```

`rec_020` is too short for speech-to-text, so it fails with a visible reason. `rec_021` is the same
audio as `rec_001`, so it is not processed again. In our clean run the CRM ended with 5 bookings and 9 complaints. Check them in the CRM at http://localhost:8080/bookings and http://localhost:8080/complaints. Our own view
is in Swagger, under `/meetings` and `/complaints`.
Which meeting gets which slot can vary, because workers run in parallel.

### API

Create a key for a tenant (`callpipeline`, or the seeded second tenant `nova`). Creating a new key replaces
the old one.

```bash
docker compose run --rm ingest dotnet cli/CallPipeline.Cli.dll api-key callpipeline
curl -H "X-Api-Key: <key>" http://localhost:8000/recordings
curl -H "X-Api-Key: <key>" http://localhost:8000/recordings/rec_001/transcript
curl -H "X-Api-Key: <key>" http://localhost:8000/meetings
curl -H "X-Api-Key: <key>" http://localhost:8000/complaints
```

Or use Swagger at http://localhost:8000/swagger, with the key under **Authorize**. Times are UTC.
Another tenant's recording returns 404, and a missing or unknown key returns 401.

### Failure scenarios

Kill a worker while it runs. Its recording is picked up by another worker when the 2-minute lease expires:

```bash
docker kill $(docker compose ps -q worker | head -n 1)
```

Break the speech-to-text key, then fix it. Failed calls are retried up to 5 times, then stay `failed`
at their step. Change `ELEVENLABS_API_KEY` in `.env`, run `docker compose up -d --scale worker=3`
after each change, and queue the failed recordings again from their failed step:

```bash
docker compose run --rm ingest dotnet cli/CallPipeline.Cli.dll reprocess callpipeline
```

If the key is fixed before the retries run out, the recordings recover without `reprocess`.

### Tests

```bash
dotnet test
```

Docker must be running: the tests start their own Postgres.

### Start again

```bash
docker compose down -v
```

## Repository

- `recordings/`: call recordings (Turkish)
- `manifest.json`: the recordings, their tenant (`callpipeline`) and when each call took place
- `crm-mock/`: a deliberately unreliable mock CRM. See [`crm-mock/README.md`](crm-mock/README.md).
- `db/init/`: schema, roles, Row Level Security, queue and seed data
- `src/`: API, CLI, worker, core logic and infrastructure
- `tests/`: xUnit tests against a real Postgres (Testcontainers)
- `DECISIONS.md`: key decisions, alternatives and assumptions
- `AI-Agents.md`: how AI tools were used, and what was kept, changed or rejected
