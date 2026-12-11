"""Минимальный клиент SNMPv2c. Поддерживает только чтение GETNEXT."""

import secrets
import socket
import time
from dataclasses import dataclass


class DecodeError(ValueError):
    pass


def tlv(tag, body):
    size = len(body)
    if size < 128:
        length = bytes([size])
    else:
        raw = size.to_bytes((size.bit_length() + 7) // 8, "big")
        length = bytes([128 | len(raw)]) + raw
    return bytes([tag]) + length + body


def integer(number):
    size = max(1, (number.bit_length() + 8) // 8)
    return tlv(2, number.to_bytes(size, "big", signed=True))


def base128(number):
    parts = [number & 127]
    while number > 127:
        number >>= 7
        parts.append(128 | (number & 127))
    return bytes(reversed(parts))


def object_id(oid):
    return tlv(6, base128(oid[0] * 40 + oid[1]) + b"".join(map(base128, oid[2:])))


class Reader:
    def __init__(self, data):
        self.data = memoryview(data)
        self.pos = 0

    def take(self, size):
        end = self.pos + size
        if end > len(self.data):
            raise DecodeError("Оборванный BER")
        result = self.data[self.pos:end]
        self.pos = end
        return result

    def read(self, expected=None):
        tag, size = self.take(2)
        if size >= 128:
            count = size & 127
            if count not in (1, 2, 3, 4):
                raise DecodeError("Неподдерживаемая длина BER")
            size = int.from_bytes(self.take(count), "big")
        body = self.take(size)
        if expected is not None and tag != expected:
            raise DecodeError("Неожиданный тип BER")
        return tag, body

    def block(self, tag):
        return Reader(self.read(tag)[1])

    def number(self):
        return read_number(self.read(2)[1], signed=True)

    def done(self):
        if self.pos != len(self.data):
            raise DecodeError("Лишние данные BER")


def read_number(raw, signed=False):
    if not 1 <= len(raw) <= 9:
        raise DecodeError("Некорректное целое BER")
    return int.from_bytes(raw, "big", signed=signed)


def decode_oid(raw):
    parts = []
    number = 0
    pending = False
    for octet in raw:
        number = (number << 7) | (octet & 127)
        if number > 0xFFFFFFFF + 80:
            raise DecodeError("Слишком большой компонент OID")
        pending = bool(octet & 128)
        if not pending:
            parts.append(number)
            number = 0
    if pending or not parts or len(parts) > 127:
        raise DecodeError("Некорректный OID")
    first = min(2, parts[0] // 40)
    return (first, parts[0] - first * 40, *parts[1:])


def encode_request(request_id, community, oid):
    binding = tlv(48, object_id(oid) + tlv(5, b""))
    pdu = integer(request_id) + integer(0) + integer(0) + tlv(48, binding)
    return tlv(48, integer(1) + tlv(4, community) + tlv(0xA1, pdu))


def decode_response(data, request_id, community):
    frame = Reader(data)
    msg = frame.block(48)
    frame.done()
    if msg.number() != 1 or msg.read(4)[1] != community:
        raise DecodeError("Чужой ответ SNMP")
    pdu = msg.block(0xA2)
    msg.done()
    if pdu.number() != request_id:
        raise DecodeError("Чужой запрос SNMP")
    error = pdu.number()
    pdu.number()
    bindings = pdu.block(48)
    pdu.done()
    if error:
        return None
    binding = bindings.block(48)
    bindings.done()
    oid = decode_oid(binding.read(6)[1])
    tag, raw = binding.read()
    binding.done()
    if tag in (0x80, 0x81, 0x82):
        return oid, tag, None
    if tag in (2, 0x41, 0x42, 0x43, 0x46):
        return oid, tag, read_number(raw, signed=tag == 2)
    if tag == 6:
        return oid, tag, decode_oid(raw)
    return oid, tag, bytes(raw)


@dataclass
class Walk:
    rows: dict
    complete: bool


class Client:
    WALK_TIMEOUT = 30

    def __init__(self, device, timeout, retries, on_response, stopping):
        self.device = device
        self.timeout = timeout
        self.retries = retries
        self.on_response = on_response
        self.stopping = stopping

    def next(self, sock, oid, walk_deadline):
        request_id = secrets.randbelow(0x7FFFFFFF) + 1
        community = self.device.community.encode("utf-8")
        packet = encode_request(request_id, community, oid)
        for _ in range(self.retries + 1):
            if self.stopping.is_set() or time.monotonic() >= walk_deadline:
                break
            try:
                sock.settimeout(self.timeout)
                sock.send(packet)
                deadline = min(walk_deadline, time.monotonic() + self.timeout)
                while not self.stopping.is_set():
                    remaining = deadline - time.monotonic()
                    if remaining <= 0:
                        break
                    sock.settimeout(remaining)
                    reply = sock.recv(65535)
                    try:
                        result = decode_response(reply, request_id, community)
                    except DecodeError:
                        continue
                    self.on_response()
                    return True, result
            except OSError:
                continue
        return False, None

    def walk(self, prefix):
        rows = {}
        cursor = prefix
        walk_deadline = time.monotonic() + self.WALK_TIMEOUT
        try:
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
                sock.connect((self.device.host, self.device.port))
                while time.monotonic() < walk_deadline:
                    answered, binding = self.next(sock, cursor, walk_deadline)
                    if not answered or binding is None:
                        return Walk(rows, False)
                    oid, tag, value = binding
                    if tag in (0x80, 0x81, 0x82) or oid[:len(prefix)] != prefix:
                        return Walk(rows, True)
                    if oid <= cursor:
                        return Walk(rows, False)
                    rows[oid[len(prefix):]] = (tag, value)
                    cursor = oid
        except OSError:
            pass
        return Walk(rows, False)
