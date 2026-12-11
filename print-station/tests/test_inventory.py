import http.client
import re
import tempfile
import threading
import unittest
from contextlib import closing
from pathlib import Path
from types import SimpleNamespace

from print_station.config import Device
from print_station.storage import Store
from print_station.web import Server, device_sort, sorted_devices


class InventoryTests(unittest.TestCase):
    def test_sort_directions_and_ties(self):
        printers = [
            ("ten", "PRINTER 10", "m430", "172.31.0.151", "Склад", "online", "2026-11-30T21:59:00+00:00"),
            ("south", "PRINTER 2", "M611", "172.31.0.29", "Цех", "waiting", None),
            ("north", "PRINTER 2", "M611", "172.31.0.9", "ресепшн", "offline", "2026-12-01T22:00:00+00:00"),
            ("one", "PRINTER 1", "m431", "172.31.1.1", "Опенспейс", "stale", "2026-12-01T00:00:00+00:00"),
            ("twin", "printer 2", "m611", "172.31.0.29", "цех", "waiting", None),
        ]
        devices = [dict(zip(("id", "name", "model", "host", "location", "connection", "response_at"), row))
                   for row in printers]
        expected = {
            "name": ("one north south twin ten", "ten north south twin one"),
            "model": ("ten one north south twin", "north south twin one ten"),
            "ip": ("north south twin ten one", "one ten south twin north"),
            "location": ("one north ten south twin", "south twin ten north one"),
            "connection": ("north one south twin ten", "ten south twin one north"),
            "last": ("ten one north south twin", "north one ten south twin"),
        }
        for key, directions in expected.items():
            for direction, order in zip(("asc", "desc"), directions):
                with self.subTest(key=key, direction=direction):
                    self.assertEqual([r["id"] for r in sorted_devices(devices, (key, direction))], order.split())

        self.assertEqual(device_sort({}), ("name", "asc"))
        self.assertEqual(device_sort({"sort": ["last"]}), ("last", "desc"))
        self.assertEqual(device_sort({"sort": ["connection"]}), ("connection", "asc"))
        self.assertEqual(device_sort({"sort": ["bogus"], "dir": ["desc"]}), ("name", "asc"))
        self.assertEqual(device_sort({"sort": ["ip"], "dir": [""]}), ("name", "asc"))

    def test_home_and_legacy_links_use_configured_ids(self):
        devices = (
            Device("area-west", "HP M430", "PRINTER 2", "Запад", "172.31.0.151", "fixture"),
            Device("area-east", "HP M428", "PRINTER 2", "Восток", "172.31.0.9", "fixture"),
            Device("openspace-m611", "HP M611", "PRINTER 7", "Опенспейс", "172.31.1.28", "fixture"),
        )
        with tempfile.TemporaryDirectory() as work:
            store = Store(Path(work) / "station.sqlite3")
            store.initialize(devices)
            store.initialize((*devices, Device("removed", "M404", "REMOVED", "", "172.31.0.1", "fixture")))
            with Server(SimpleNamespace(host="127.0.0.1", port=0, devices=devices), store) as server:
                thread = threading.Thread(target=server.serve_forever)
                thread.start()
                try:
                    self.check_routes(server.server_port)
                finally:
                    server.shutdown()
                    thread.join()

    def check_routes(self, port):
        home = self.fetch(port, "/")
        self.assertEqual(home, self.fetch(port, "/?device=openspace-m611&view=devices"))
        self.assertEqual(home, self.fetch(port, "/?device=removed&view=devices"))
        self.assertEqual(home, self.fetch(port, "/?sort=unknown&dir=desc"))
        self.assertEqual(home, self.fetch(port, "/?sort=ip&dir="))
        for fragment in ("nav-band", "device-model", "<h1>", "REMOVED"):
            self.assertNotIn(fragment, home)
        self.assertIn('<a class="brand" href="/">', home)
        self.assertIn('<title>Мониторинг печати</title>', home)
        self.assertIn('<link rel="icon" href="/printer.svg" type="image/svg+xml">', home)
        self.assertIn('src="/printer.svg" alt=""', home)
        self.assertIn('<strong class="connection waiting">Ожидание опроса</strong>', home)
        self.assertIn('<svg xmlns="http://www.w3.org/2000/svg"',
                      self.fetch(port, "/printer.svg", "image/svg+xml"))
        self.assertIn('aria-sort="ascending"><a href="/?sort=name&amp;dir=desc"', home)
        self.assertIn('href="/?sort=last&amp;dir=desc"', home)
        self.assertEqual(len(re.findall(r"/\?sort=", home)), 6)

        sorted_home = self.fetch(port, "/?sort=ip&dir=desc")
        self.assertLess(sorted_home.index("device=area-west"), sorted_home.index("device=area-east"))
        self.assertIn('aria-sort="descending"><a href="/?sort=ip&amp;dir=asc"', sorted_home)
        west = self.fetch(port, "/?device=area-west&view=status")
        east = self.fetch(port, "/?device=area-east")
        self.assertIn("172.31.0.151", west)
        self.assertIn("172.31.0.9", east)
        self.assertNotIn("172.31.0.151", east)
        card = self.fetch(port, "/?device=openspace-m611&view=status")
        self.assertIn("<title>PRINTER 7 — Мониторинг печати</title>", card)
        self.assertIn("HP M611", card)
        self.assertIn("172.31.1.28", card)
        self.assertIn("Опенспейс", card)
        self.assertIn('<a class="brand" href="/">', card)
        self.assertIn("Сведения</a>", card)
        self.assertIn("Журнал событий</a>", card)
        self.assertNotIn("Устройства</a>", card)
        history = self.fetch(port, "/?device=openspace-m611&view=counters")
        self.assertIn("Накопительный счётчик ведёт принтер.", history)
        self.assertIn("История накапливается с момента подключения устройства.", history)
        events = self.fetch(port, "/?device=openspace-m611&view=events")
        self.assertIn('<a class="brand" href="/">', events)
        self.assertIn("Событий пока нет", events)

    def fetch(self, port, path, content_type="text/html; charset=utf-8"):
        with closing(http.client.HTTPConnection("127.0.0.1", port, timeout=2)) as conn:
            conn.request("GET", path)
            response = conn.getresponse()
            self.assertEqual(response.status, 200)
            self.assertEqual(response.getheader("Content-Type"), content_type)
            return response.read().decode()
