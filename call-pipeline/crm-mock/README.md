# Mock CRM

A small stand-in for an external CRM, used for local development and testing. Meetings are booked and
complaints are filed here. With `CHAOS=1` it behaves like an unreliable third-party API: it rate-limits,
returns random errors, is sometimes slow, and occasionally stores a write but never sends the response.
The pipeline is built to handle all of these without losing or duplicating anything.

Standard library Python only, no dependencies.

## Run

```bash
python3 crm-mock/server.py
# or
docker build -t callpipeline-crm-mock crm-mock && docker run -p 8080:8080 callpipeline-crm-mock
```

`docker compose up` starts it automatically on port 8080.

## Settings

| Variable | Default | Meaning |
|---|---|---|
| `PORT` | `8080` | Port to listen on |
| `CHAOS` | `1` | `1` = inject failures, `0` = always behave |
| `CHAOS_SEED` | unset | Seed for a reproducible failure sequence |
| `STATE_FILE` | `crm-mock/state.json` | Where bookings and complaints are kept. Delete it to start over. |
| `FAIL_RATE` | `0.15` | Share of requests answered with `500` |
| `DELAY_RATE` | `0.10` | Share of requests that are slow |
| `DELAY_SECONDS` | `8` | How slow a slow request is |
| `DROP_RATE` | `0.05` | Share of successful writes whose response is never sent |
| `MAX_RPS` | `2` | Requests per second (across all clients) before `429` |

## API

Every `POST` needs an `Idempotency-Key` header:

- Same key, same body → the stored response is returned again with `Idempotent-Replayed: true`; nothing new is created.
- Same key, different body → `422`.
- A `409` ("slot already booked") is also stored under its key, so trying another slot needs a new key.

### `GET /slots`

Hourly meeting slots and whether each is still free. `slot_start` values must be sent back exactly as listed.

```json
{
  "timezone": "Europe/Istanbul",
  "slots": [
    { "start": "2026-11-02T10:00:00+03:00", "end": "2026-11-02T11:00:00+03:00", "available": true }
  ]
}
```

### `POST /bookings`

```json
{
  "call_id": "demo/rec_001",
  "slot_start": "2026-11-02T10:00:00+03:00",
  "requested_start": "2026-11-02T09:30:00+03:00",
  "note": "optional"
}
```

| Status | Meaning |
|---|---|
| `201` | Booked; the body is the booking (`id`, `call_id`, `slot_start`, …) |
| `409` | Slot already booked |
| `422` | Unknown slot or missing field |

### `POST /complaints`

```json
{ "call_id": "demo/rec_002", "summary": "Delivery arrived damaged; customer wants a replacement." }
```

| Status | Meaning |
|---|---|
| `201` | Filed; the body is the complaint (`id`, `call_id`, `summary`, …) |
| `422` | Missing field |

### `GET /bookings`, `GET /complaints`

Everything stored so far, as `{"bookings": [...]}` and `{"complaints": [...]}`. Never affected by chaos,
so a client can check whether an uncertain write actually went through.

### `GET /health`

Always answers `200`, chaos or not.

## Failures with `CHAOS=1`

- `429 Too Many Requests` with `Retry-After: 1` above `MAX_RPS`
- `500 Internal Server Error` before anything is written
- Slow responses (`DELAY_SECONDS`)
- A successful write whose connection is closed before the response is sent: the record exists, but the
  client only sees a dropped connection
