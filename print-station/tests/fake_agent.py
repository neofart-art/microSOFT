"""Локальный UDP-агент с контрольными ответами для тестов."""

import json
import socket
from pathlib import Path
from threading import Event, Thread

from print_station.collect import COLOR_VALUE, ERRORS, MARKER_COUNT, MARKER_UNIT, SUPPLIES
from print_station.snmp import Reader, decode_oid, integer, object_id, tlv


def m430():
    return {
        (*ERRORS, 9): (4, b"\x00"),
        (*MARKER_UNIT, 9, 1): (2, 7),
        (*MARKER_COUNT, 9, 1): (0x41, 7144),
        (*SUPPLIES, 3, 9, 1): (2, 1),
        (*SUPPLIES, 6, 9, 1): (4, "Черный картридж HP 59A (CF259A)".encode()),
        (*SUPPLIES, 7, 9, 1): (2, 19),
        (*SUPPLIES, 8, 9, 1): (2, 100),
        (*SUPPLIES, 9, 9, 1): (2, 65),
        (*COLOR_VALUE, 9, 1): (4, b"black"),
    }


def fixture_config(directory, snmp_port, web_port):
    config = json.loads((Path(__file__).parents[1] / "packaging/config.example.json").read_text())
    config.update(web={"host": "127.0.0.1", "port": web_port},
                  database=str(Path(directory) / "station.db"))
    config["poll"].update(timeout=0.1, retries=0)
    config["devices"][0].update(host="127.0.0.1", port=snmp_port, community="fixture-secret")
    return config


class Agent:
    def __init__(self, rows=None):
        self.rows = m430() if rows is None else rows
        self.requests = []
        self.failure = None
        self.socket = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.socket.bind(("127.0.0.1", 0))
        self.socket.settimeout(0.1)
        self.port = self.socket.getsockname()[1]
        self.stop = Event()
        self.thread = Thread(target=self.run, daemon=True)

    def __enter__(self):
        self.thread.start()
        return self

    def __exit__(self, *exc):
        self.stop.set()
        self.thread.join()
        self.socket.close()
        if self.failure:
            raise self.failure

    @staticmethod
    def read_request(data):
        message = Reader(data).block(48)
        assert message.number() == 1
        community = bytes(message.read(4)[1])
        request = message.block(0xA1)
        message.done()
        request_id = request.number()
        assert request.number() == 0
        assert request.number() == 0
        bindings = request.block(48)
        binding = bindings.block(48)
        oid = decode_oid(binding.read(6)[1])
        assert not binding.read(5)[1]
        binding.done()
        bindings.done()
        request.done()
        return community, request_id, oid

    def run(self):
        while not self.stop.is_set():
            try:
                data, peer = self.socket.recvfrom(65535)
            except TimeoutError:
                continue
            try:
                community, request_id, cursor = self.read_request(data)
                self.requests.append(cursor)
                rows = self.rows
                if rows is None:
                    continue
                oid = min((key for key in rows if key > cursor), default=cursor)
                tag, value = rows[oid] if oid != cursor else (0x82, b"")
                if isinstance(value, int):
                    body = integer(value) if tag == 2 else tlv(tag, value.to_bytes(5, "big").lstrip(b"\x00") or b"\x00")
                else:
                    body = tlv(tag, value)
                bindings = tlv(48, tlv(48, object_id(oid) + body))
                response = integer(request_id) + integer(0) + integer(0) + bindings
                self.socket.sendto(tlv(48, integer(1) + tlv(4, community) + tlv(0xA2, response)), peer)
            except Exception as error:
                self.failure = error
                return
