"""Mock CRM for local development: a small, intentionally unreliable HTTP API.

Python standard library only:  python3 crm-mock/server.py

Settings (environment variables):
  PORT               port to listen on                         (8080)
  CHAOS              1 = inject failures, 0 = always behave    (1)
  CHAOS_SEED         seed for a reproducible failure sequence  (unset)
  STATE_FILE         where bookings and complaints are kept    (crm-mock/state.json)
  FAIL_RATE          share of requests answered with 500       (0.15)
  DELAY_RATE         share of requests that are slow           (0.10)
  DELAY_SECONDS      how slow a slow request is                (8)
  DROP_RATE          share of successful writes whose response is never sent (0.05)
  MAX_RPS            requests per second before 429            (2)
"""

from __future__ import annotations

import json
import os
import random
import secrets
import threading
import time
from datetime import datetime, timezone
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import urlsplit

BASE_DIR = Path(__file__).resolve().parent


def env_float(name: str, default: float) -> float:
    return float(os.environ.get(name, default))


class Settings:
    port = int(os.environ.get("PORT", "8080"))
    chaos = os.environ.get("CHAOS", "1") != "0"
    state_file = Path(os.environ.get("STATE_FILE", BASE_DIR / "state.json"))
    fail_rate = env_float("FAIL_RATE", 0.15)
    delay_rate = env_float("DELAY_RATE", 0.10)
    delay_seconds = env_float("DELAY_SECONDS", 8)
    drop_rate = env_float("DROP_RATE", 0.05)
    max_rps = int(os.environ.get("MAX_RPS", "2"))


class Chaos:
    """Decides, per request, whether something goes wrong."""

    def __init__(self, enabled: bool, seed: str | None):
        self.enabled = enabled
        self.rng = random.Random(seed)
        self.guard = threading.Lock()
        self.window_start = 0
        self.window_count = 0

    def roll(self, rate: float) -> bool:
        with self.guard:
            return self.enabled and self.rng.random() < rate

    def over_limit(self) -> bool:
        if not self.enabled:
            return False
        second = int(time.time())
        with self.guard:
            if second != self.window_start:
                self.window_start, self.window_count = second, 0
            self.window_count += 1
            return self.window_count > Settings.max_rps


class Store:
    """Calendar, bookings, complaints and idempotency records, persisted to a JSON file."""

    def __init__(self, calendar_path: Path, state_path: Path):
        calendar = json.loads(calendar_path.read_text(encoding="utf-8"))
        self.timezone = calendar["timezone"]
        self.slots = calendar["slots"]
        self.slot_by_start = {slot["start"]: slot for slot in self.slots}
        self.state_path = state_path
        self.guard = threading.Lock()
        if state_path.exists():
            self.data = json.loads(state_path.read_text(encoding="utf-8"))
        else:
            self.data = {"bookings": [], "complaints": [], "idempotency": {}}

    def persist(self) -> None:
        temp = self.state_path.with_name(self.state_path.name + ".tmp")
        temp.write_text(json.dumps(self.data, ensure_ascii=False, indent=2), encoding="utf-8")
        temp.replace(self.state_path)

    def is_free(self, start: str) -> bool:
        slot = self.slot_by_start[start]
        return slot["available"] and all(b["slot_start"] != start for b in self.data["bookings"])

    def calendar(self) -> dict:
        return {
            "timezone": self.timezone,
            "slots": [{"start": s["start"], "end": s["end"], "available": self.is_free(s["start"])}
                      for s in self.slots],
        }

    def add_booking(self, body: dict) -> tuple[int, dict]:
        call_id, start = body.get("call_id"), body.get("slot_start")
        if not call_id or not start:
            return 422, {"error": "call_id and slot_start are required"}
        if start not in self.slot_by_start:
            return 422, {"error": "no such slot"}
        if not self.is_free(start):
            return 409, {"error": "slot is already booked"}
        record = {
            "id": new_id("bk"),
            "call_id": call_id,
            "slot_start": start,
            "requested_start": body.get("requested_start"),
            "note": body.get("note"),
            "created_at": utc_now(),
        }
        self.data["bookings"].append(record)
        return 201, record

    def add_complaint(self, body: dict) -> tuple[int, dict]:
        call_id, summary = body.get("call_id"), body.get("summary")
        if not call_id or not summary:
            return 422, {"error": "call_id and summary are required"}
        record = {"id": new_id("cp"), "call_id": call_id, "summary": summary, "created_at": utc_now()}
        self.data["complaints"].append(record)
        return 201, record


def new_id(prefix: str) -> str:
    return f"{prefix}_{secrets.token_hex(5)}"


def utc_now() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


STORE = Store(BASE_DIR / "calendar.json", Settings.state_file)
CHAOS = Chaos(Settings.chaos, os.environ.get("CHAOS_SEED"))
CREATORS = {"/bookings": STORE.add_booking, "/complaints": STORE.add_complaint}


class CrmHandler(BaseHTTPRequestHandler):
    server_version = "MockCRM/2.0"

    def log_message(self, format: str, *args) -> None:
        print(f"[{utc_now()}] {self.address_string()} {format % args}", flush=True)

    # --- helpers -------------------------------------------------------

    def reply(self, status: int, payload: dict, extra_headers: dict | None = None) -> None:
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        for name, value in (extra_headers or {}).items():
            self.send_header(name, value)
        self.end_headers()
        self.wfile.write(body)

    def json_body(self) -> dict | None:
        size = int(self.headers.get("Content-Length") or 0)
        raw = self.rfile.read(size) if size else b""
        try:
            parsed = json.loads(raw or b"{}")
        except ValueError:
            return None
        return parsed if isinstance(parsed, dict) else None

    def failed_by_chaos(self) -> bool:
        """Applies rate limiting, slowness and random errors. True if a failure was sent."""
        if CHAOS.over_limit():
            self.reply(HTTPStatus.TOO_MANY_REQUESTS, {"error": "too many requests"}, {"Retry-After": "1"})
            return True
        if CHAOS.roll(Settings.delay_rate):
            time.sleep(Settings.delay_seconds)
        if CHAOS.roll(Settings.fail_rate):
            self.reply(HTTPStatus.INTERNAL_SERVER_ERROR, {"error": "internal error"})
            return True
        return False

    # --- routes --------------------------------------------------------

    def do_GET(self) -> None:
        path = urlsplit(self.path).path
        if path == "/health":
            self.reply(200, {"status": "ok", "chaos": Settings.chaos})
        elif path == "/slots":
            if not self.failed_by_chaos():
                with STORE.guard:
                    self.reply(200, STORE.calendar())
        elif path in ("/bookings", "/complaints"):
            # Read-only listings are always reliable, so clients can check what was really stored.
            collection = path.lstrip("/")
            with STORE.guard:
                self.reply(200, {collection: list(STORE.data[collection])})
        else:
            self.reply(404, {"error": "not found"})

    def do_POST(self) -> None:
        path = urlsplit(self.path).path
        create = CREATORS.get(path)
        if create is None:
            self.reply(404, {"error": "not found"})
            return
        if self.failed_by_chaos():
            return

        key = self.headers.get("Idempotency-Key")
        if not key:
            self.reply(400, {"error": "Idempotency-Key header is required"})
            return
        body = self.json_body()
        if body is None:
            self.reply(400, {"error": "body must be a JSON object"})
            return

        with STORE.guard:
            earlier = STORE.data["idempotency"].get(key)
            if earlier is not None:
                if (earlier["path"], earlier["request"]) != (path, body):
                    self.reply(422, {"error": "Idempotency-Key was already used for a different request"})
                else:
                    self.reply(earlier["status"], earlier["response"], {"Idempotent-Replayed": "true"})
                return

            status, response = create(body)
            # Final outcomes (including "slot taken") are remembered under the key.
            if status in (200, 201, 409):
                STORE.data["idempotency"][key] = {
                    "path": path, "request": body, "status": status, "response": response,
                }
                STORE.persist()

        if status == 201 and CHAOS.roll(Settings.drop_rate):
            # The write is stored, but the client never gets the answer.
            self.close_connection = True
            return
        self.reply(status, response)


def main() -> None:
    mode = "on" if Settings.chaos else "off"
    print(f"Mock CRM listening on :{Settings.port} (chaos {mode}, state {Settings.state_file})", flush=True)
    ThreadingHTTPServer(("0.0.0.0", Settings.port), CrmHandler).serve_forever()


if __name__ == "__main__":
    main()
