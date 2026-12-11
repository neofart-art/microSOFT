import json
import sqlite3
from contextlib import contextmanager
from datetime import datetime, timezone


SCHEMA = """
CREATE TABLE IF NOT EXISTS devices (
    id TEXT PRIMARY KEY, model TEXT NOT NULL, name TEXT NOT NULL,
    location TEXT NOT NULL, host TEXT NOT NULL, attempted_at TEXT, response_at TEXT,
    failures INTEGER NOT NULL DEFAULT 0, connection TEXT NOT NULL DEFAULT 'waiting'
);
CREATE TABLE IF NOT EXISTS polls (
    device_id TEXT NOT NULL REFERENCES devices(id), kind TEXT NOT NULL,
    attempted_at TEXT, response_at TEXT, success_at TEXT, outcome TEXT, payload TEXT,
    PRIMARY KEY (device_id, kind)
);
CREATE TABLE IF NOT EXISTS counter_readings (
    device_id TEXT NOT NULL REFERENCES devices(id), marker TEXT NOT NULL,
    sampled_at TEXT NOT NULL, value TEXT NOT NULL, unit INTEGER,
    PRIMARY KEY (device_id, marker, sampled_at)
);
CREATE INDEX IF NOT EXISTS counters_by_date ON counter_readings(device_id, sampled_at);
CREATE TABLE IF NOT EXISTS supply_readings (
    device_id TEXT NOT NULL REFERENCES devices(id), sampled_at TEXT NOT NULL,
    payload TEXT NOT NULL, PRIMARY KEY (device_id, sampled_at)
);
CREATE TABLE IF NOT EXISTS events (
    id INTEGER PRIMARY KEY, device_id TEXT NOT NULL REFERENCES devices(id),
    code TEXT NOT NULL, name TEXT NOT NULL, opened_at TEXT NOT NULL, closed_at TEXT
);
CREATE UNIQUE INDEX IF NOT EXISTS events_open ON events(device_id, code) WHERE closed_at IS NULL;
CREATE INDEX IF NOT EXISTS events_by_date ON events(device_id, opened_at DESC);
"""


def utc_now():
    return datetime.now(timezone.utc).isoformat(timespec="microseconds")


class Store:
    def __init__(self, path):
        self.path = path

    @contextmanager
    def connect(self, read=False):
        db = sqlite3.connect(self.path, timeout=5)
        db.row_factory = sqlite3.Row
        try:
            db.execute("PRAGMA foreign_keys=ON")
            if read:
                db.execute("PRAGMA query_only=ON")
                db.execute("BEGIN")
            with db:
                yield db
        finally:
            db.close()

    def initialize(self, devices):
        with self.connect() as db:
            db.execute("PRAGMA journal_mode=WAL")
            db.executescript(SCHEMA)
            db.executemany(
                """INSERT INTO devices(id, model, name, location, host) VALUES (?, ?, ?, ?, ?)
                ON CONFLICT(id) DO UPDATE SET model=excluded.model, name=excluded.name,
                location=excluded.location, host=excluded.host""",
                [(d.id, d.model, d.name, d.location, d.host) for d in devices],
            )

    def attempt(self, device_id, group, at):
        with self.connect() as db:
            db.execute("UPDATE devices SET attempted_at=? WHERE id=?", (at, device_id))
            db.execute(
                """INSERT INTO polls(device_id, kind, attempted_at) VALUES (?, ?, ?)
                ON CONFLICT(device_id, kind) DO UPDATE SET attempted_at=excluded.attempted_at""",
                (device_id, group, at),
            )

    def record(self, device_id, group, attempted, result):
        payload, response = result.data, result.response_at
        serialized = json.dumps(payload, ensure_ascii=False) if payload is not None else None
        timestamp = response or attempted
        outcome = "ok" if payload is not None else ("unavailable" if response else "no_reply")
        with self.connect() as db:
            db.execute(
                """INSERT INTO polls(device_id, kind, attempted_at, response_at, success_at,
                    outcome, payload) VALUES (?, ?, ?, ?, ?, ?, ?)
                ON CONFLICT(device_id, kind) DO UPDATE SET
                    attempted_at=excluded.attempted_at,
                    response_at=coalesce(excluded.response_at, polls.response_at),
                    success_at=coalesce(excluded.success_at, polls.success_at),
                    outcome=excluded.outcome, payload=coalesce(excluded.payload, polls.payload)""",
                (device_id, group, attempted, response, timestamp if payload is not None else None,
                 outcome, serialized),
            )
            if response:
                self.online(db, device_id, response, group)
            elif group == "status":
                self.missed(db, device_id, attempted)
            if payload is None:
                return
            if group == "status":
                self.errors(db, device_id, timestamp, payload["bits"])
            elif group == "counters":
                db.executemany(
                    "INSERT INTO counter_readings VALUES (?, ?, ?, ?, ?)",
                    [(device_id, marker, timestamp, str(row["value"]), row["unit"])
                     for marker, row in payload.items()],
                )
            elif group == "supplies":
                db.execute("INSERT INTO supply_readings VALUES (?, ?, ?)",
                           (device_id, timestamp, serialized))

    @staticmethod
    def online(db, device_id, response, group):
        db.execute(
            """UPDATE devices SET response_at=?, connection='online',
            failures=CASE WHEN ?='status' OR connection='offline' THEN 0 ELSE failures END
            WHERE id=?""", (response, group, device_id),
        )
        db.execute(
            "UPDATE events SET closed_at=? WHERE device_id=? AND code='offline' AND closed_at IS NULL",
            (response, device_id),
        )

    @staticmethod
    def missed(db, device_id, timestamp):
        state = db.execute("SELECT failures FROM devices WHERE id=?", (device_id,)).fetchone()
        failures = min(state["failures"] + 1, 3)
        db.execute("UPDATE devices SET failures=?, connection=? WHERE id=?",
                   (failures, "offline" if failures == 3 else "stale", device_id))
        if failures == 3:
            Store.open_event(db, device_id, "offline", "Нет связи", timestamp)

    @staticmethod
    def open_event(db, device_id, code, name, timestamp):
        db.execute(
            """INSERT INTO events(device_id, code, name, opened_at) VALUES (?, ?, ?, ?)
            ON CONFLICT(device_id, code) WHERE closed_at IS NULL DO NOTHING""",
            (device_id, code, name, timestamp),
        )

    @staticmethod
    def errors(db, device_id, timestamp, bits):
        from .collect import ERROR_NAMES

        active = {f"bit:{bit}": ERROR_NAMES[bit] if bit < len(ERROR_NAMES) else f"Неизвестный бит {bit}"
                  for bit in bits}
        previous = db.execute(
            "SELECT id, code FROM events WHERE device_id=? AND code LIKE 'bit:%' AND closed_at IS NULL",
            (device_id,),
        ).fetchall()
        db.executemany("UPDATE events SET closed_at=? WHERE id=?",
                       [(timestamp, event["id"]) for event in previous if event["code"] not in active])
        for code, name in active.items():
            Store.open_event(db, device_id, code, name, timestamp)

    @staticmethod
    def device(db, device_id):
        return db.execute("SELECT * FROM devices WHERE id=?", (device_id,)).fetchone()

    @staticmethod
    def polls(db, device_id):
        return {row["kind"]: dict(row) | {"data": json.loads(row["payload"] or "null")}
                for row in db.execute("SELECT * FROM polls WHERE device_id=?", (device_id,))}

    @staticmethod
    def events(db, device_id, active=False):
        query = "SELECT * FROM events WHERE device_id=?"
        if active:
            query += " AND closed_at IS NULL"
        return db.execute(query + " ORDER BY opened_at DESC, id DESC", (device_id,)).fetchall()

    @staticmethod
    def counter_history(db, device_id, start, end):
        return db.execute(
            """SELECT * FROM counter_readings WHERE device_id=? AND sampled_at>=? AND sampled_at<?
            ORDER BY sampled_at, marker""", (device_id, start, end),
        ).fetchall()
