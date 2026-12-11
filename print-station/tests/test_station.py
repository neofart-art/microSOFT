import http.client
import json
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from contextlib import closing
from datetime import datetime, timedelta, timezone
from pathlib import Path

from fake_agent import Agent, fixture_config, m430
from print_station.__main__ import backup, serve
from print_station.collect import ERRORS, SUPPLIES, Result, error_flags, remaining, supplies
from print_station.config import Device, Originality, load
from print_station.history import date_range, summarize
from print_station.snmp import Client, DecodeError, Reader
from print_station.storage import Store
from print_station.web import supply_table


class StationTests(unittest.TestCase):
    def setUp(self):
        self.work = tempfile.TemporaryDirectory()
        self.addCleanup(self.work.cleanup)
        self.db = Path(self.work.name) / "station.db"
        self.device = Device("pilot", "M430", "Printer", "Ресепшн", "127.0.0.1", "private-test")
        self.store = Store(self.db)
        self.store.initialize([self.device])
        self.start = datetime(2026, 12, 10, 21, 0, tzinfo=timezone.utc)

    def save(self, group, minute, data, reply=True):
        stamp = (self.start + timedelta(minutes=minute)).isoformat(timespec="microseconds")
        self.store.attempt("pilot", group, stamp)
        self.store.record("pilot", group, stamp, Result(data, stamp if reply else None))
        return stamp

    def client(self, agent, originality=None):
        device = Device("pilot", "M430", "Printer", "Ресепшн", "127.0.0.1",
                        "private-test", agent.port, originality)
        return Client(device, 0.1, 0, lambda: None, threading.Event())

    def test_udp_flags_and_error_lifecycle(self):
        with Agent() as agent:
            client = self.client(agent)
            self.save("status", 0, error_flags(client))
            agent.rows = {(*ERRORS, 9): (4, b"\x08")}
            opened = self.save("status", 1, error_flags(client))
            self.save("status", 2, error_flags(client))
            agent.rows = None
            self.save("status", 3, error_flags(client), reply=False)
            self.store = Store(self.db)
            self.store.initialize([self.device])
            with self.store.connect(read=True) as db:
                event, = self.store.events(db, "pilot")
                self.assertEqual(event["name"], "Открыта крышка")
                self.assertEqual(event["opened_at"], opened)
                self.assertIsNone(event["closed_at"])
            agent.rows = {(*ERRORS, 9): (4, b"\x00")}
            closed = self.save("status", 4, error_flags(client))
        with self.store.connect(read=True) as db:
            event, = self.store.events(db, "pilot")
            self.assertEqual(event["closed_at"], closed)

    def test_partial_unknown_and_offline(self):
        self.save("status", 0, {"bits": [1, 3, 21]})
        self.save("counters", 0, {"9.1": {"value": 7144, "unit": 7}})
        self.save("status", 1, None)
        with self.store.connect(read=True) as db:
            self.assertEqual(self.store.device(db, "pilot")["connection"], "online")
            self.assertEqual(len(self.store.events(db, "pilot", active=True)), 3)
            self.assertEqual(self.store.polls(db, "pilot")["status"]["outcome"], "unavailable")
        for minute in (2, 3, 4, 5):
            self.save("status", minute, None, reply=False)
        with self.store.connect(read=True) as db:
            self.assertEqual(self.store.device(db, "pilot")["connection"], "offline")
            self.assertEqual(self.store.polls(db, "pilot")["counters"]["data"]["9.1"]["value"], 7144)
            self.assertEqual(sum(event["code"] == "offline" for event in self.store.events(db, "pilot")), 1)
        self.save("status", 6, {"bits": [3]})
        with self.store.connect(read=True) as db:
            event, = self.store.events(db, "pilot", active=True)
            self.assertEqual(event["code"], "bit:3")
            self.assertEqual(self.store.device(db, "pilot")["connection"], "online")
            self.assertTrue(any(event["name"] == "Неизвестный бит 21" for event in self.store.events(db, "pilot")))

    def test_indexed_supplies_and_originality(self):
        rows = m430()
        del rows[(*SUPPLIES, 6, 9, 1)]
        rows[(*SUPPLIES, 6, 9, 2)] = (4, b"<device>")
        rows[(*SUPPLIES, 8, 9, 2)] = (2, 200)
        rows[(*SUPPLIES, 9, 9, 2)] = (2, 51)
        rows[(*SUPPLIES, 9, 10, 1)] = (2, -3)
        column = (1, 3, 6, 1, 4, 1, 99999, 10)
        rows[(*column, 9, 2)] = (2, 3)
        with Agent(rows) as agent:
            data = supplies(self.client(agent, Originality(column, 3)))
        self.assertEqual(list(data), ["9.1", "9.2", "10.1"])
        self.assertEqual(data["9.1"]["color"], "black")
        self.assertEqual(data["9.1"]["percent"], 65)
        self.assertEqual(data["9.2"]["percent"], 25.5)
        self.assertIsNone(data["9.2"]["color"])
        self.assertIsNone(data["10.1"]["percent"])
        html = supply_table({"outcome": "ok", "data": data, "success_at": None}, {"connection": "online"})
        self.assertIn("Чёрный тонер", html)
        self.assertIn("&lt;device&gt;", html)
        self.assertIn("Уровень неизвестен", html)
        self.assertEqual(html.count("Неоригинальный картридж"), 1)
        self.assertEqual(html.count("Описание от устройства"), 1)

    def test_remaining_and_unknown_values(self):
        self.assertEqual(remaining(19, None, 100), 100)
        self.assertEqual(remaining(None, -2, 0), 0)
        self.assertEqual(remaining(3, 200, 61), 30.5)
        for args in ((19, 200, 101), (3, 20, 21), (3, -2, 4), (19, 100, -3), (3, 100, None)):
            self.assertIsNone(remaining(*args))

    def test_history_and_online_backup(self):
        for minute, value, unit in [(0, 10, 7), (1, 21, 7), (2, 5, 7), (3, 8, 7), (4, 9, 8), (5, 10, 42)]:
            self.save("counters", minute, {"9.1": {"value": value, "unit": unit}})
        lower, upper = date_range({"from": ["2026-12-11"], "to": ["2026-12-11"]})[2:]
        copy = self.db.with_name("backup.sqlite")
        with self.store.connect():
            backup(self.db, copy)
        with self.assertRaises(ValueError):
            backup(self.db, copy)
        store = Store(copy)
        with store.connect(read=True) as db:
            self.assertEqual(db.execute("PRAGMA integrity_check").fetchone()[0], "ok")
            rows = store.counter_history(db, "pilot", lower, upper)
            totals, history = summarize(rows)
            self.assertIsNone(summarize(rows[:1])[0]["9.1", 7]["first"])
        self.assertEqual(len(history), 6)
        self.assertEqual(totals["9.1", 7]["delta"], 14)
        self.assertIsNone(totals["9.1", 8]["first"])
        self.assertIsNone(totals["9.1", 42]["first"])
        self.assertEqual(history[3]["change"], "Счётчик уменьшился")
        self.assertEqual(history[1]["change"], "Сменилась единица измерения")

    def test_counter_samples_include_equal_values_and_skip_timeouts(self):
        first = self.save("counters", 0, {"9.1": {"value": 4595, "unit": 7}})
        equal = self.save("counters", 1, {"9.1": {"value": 4595, "unit": 7}})
        self.save("counters", 2, None, reply=False)
        last = self.save("counters", 3, {"9.1": {"value": 4600, "unit": 7}})
        lower, upper = date_range({"from": ["2026-12-11"], "to": ["2026-12-11"]})[2:]
        with self.store.connect(read=True) as db:
            rows = self.store.counter_history(db, "pilot", lower, upper)
            self.assertEqual([row["sampled_at"] for row in rows], [first, equal, last])
            marker = ("9.1", 7)
            self.assertIsNone(summarize(rows[:1])[0][marker]["first"])
            self.assertEqual(summarize(rows[:2])[0][marker], {"delta": 0, "first": first, "last": equal})
            self.assertEqual(summarize(rows)[0][marker], {"delta": 5, "first": first, "last": last})

    def test_invalid_ber_and_password_redaction(self):
        with self.assertRaises(DecodeError):
            Reader(b"\x04\x82\x10").read()
        self.assertNotIn("private-test", repr(self.device))

    def test_example_requires_local_snmp_community(self):
        example = Path(__file__).parents[1] / "packaging/config.example.json"
        with self.assertRaisesRegex(ValueError, "Укажите группу чтения SNMP"):
            serve(load(example))

    def test_real_http_waiting_polling_and_navigation(self):
        import socket

        with Agent() as agent, closing(socket.socket()) as listener:
            listener.bind(("127.0.0.1", 0))
            port = listener.getsockname()[1]
            listener.close()
            rows = agent.rows
            agent.rows = None
            config = fixture_config(self.work.name, agent.port, port)
            config["poll"].update(timeout=0.4, retries=1, status_interval=2, readings_interval=2)
            path = Path(self.work.name) / "config.json"
            path.write_text(json.dumps(config), encoding="utf-8")
            self.assertEqual(load(path).devices[0].host, "127.0.0.1")
            command = [sys.executable, "-m", "print_station", "--config", str(path), "serve"]
            with subprocess.Popen(command, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True) as process:
                try:
                    initial = self.wait_for(port, "/", "Ожидание опроса")
                    self.assertNotIn("7\u202f144", initial)
                    agent.rows = rows
                    status = self.wait_for(port, "/?device=reception-m430", "≈65%")
                    self.assertIn("7\u202f144 отпечатка", status)
                    self.assertIn("Активных стандартных ошибок нет", status)
                    self.assertIn("Черный картридж HP 59A", status)
                    self.assertNotIn("Неоригинальный картридж", status)
                    self.assertNotIn("fixture-secret", status)
                    count = len(agent.requests)
                    for view, expected in (("devices", "PRINTER 6"), ("supplies", "Исходные значения SNMP"),
                                           ("counters", "Недостаточно данных"), ("events", "Снятие подтверждено")):
                        body = self.fetch(port, "/?view=" + view)
                        if view == "events":
                            self.assertIn("Событий пока нет", body)
                        else:
                            self.assertIn(expected, body)
                    for _ in range(8):
                        self.assertIn("PRINTER 6", self.fetch(port, "/?sort=ip&dir=desc"))
                        self.assertIn("Состояние устройства", self.fetch(port, "/?device=reception-m430"))
                    self.assertEqual(len(agent.requests), count)
                    self.assertIn("meter.black", self.fetch(port, "/station.css"))
                    with closing(socket.socket()) as bound:
                        bound.bind(("127.0.0.1", 0))
                        bound.listen()
                        config["web"]["port"] = bound.getsockname()[1]
                        config["database"] = str(path.with_name("second.db"))
                        path.write_text(json.dumps(config), encoding="utf-8")
                        result = subprocess.run(command, capture_output=True, text=True, timeout=5)
                        self.assertEqual(result.returncode, 1)
                        self.assertIn(f"127.0.0.1:{config['web']['port']}", result.stderr)
                finally:
                    process.terminate()
                    _, logs = process.communicate(timeout=10)
                self.assertNotIn("fixture-secret", logs)

    @staticmethod
    def fetch(port, path):
        with closing(http.client.HTTPConnection("127.0.0.1", port, timeout=1)) as conn:
            conn.request("GET", path)
            response = conn.getresponse()
            assert response.status == 200
            return response.read().decode()

    def wait_for(self, port, path, text):
        deadline = time.monotonic() + 8
        while time.monotonic() < deadline:
            try:
                body = self.fetch(port, path)
                if text in body:
                    return body
            except OSError:
                pass
            time.sleep(0.03)
        self.fail(f"Нет текста в панели: {text}")


if __name__ == "__main__":
    unittest.main()
