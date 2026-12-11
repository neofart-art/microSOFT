"""Сбор и нормализация стандартных HOST-RESOURCES-MIB и Printer-MIB."""

import logging
import time
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass

from .snmp import Client


def oid(value):
    return tuple(map(int, value.split(".")))


ERRORS = oid("1.3.6.1.2.1.25.3.5.1.2")
MARKER_UNIT = oid("1.3.6.1.2.1.43.10.2.1.3")
MARKER_COUNT = oid("1.3.6.1.2.1.43.10.2.1.4")
SUPPLIES = oid("1.3.6.1.2.1.43.11.1.1")
COLOR_VALUE = oid("1.3.6.1.2.1.43.12.1.1.4")

ERROR_NAMES = (
    "Мало бумаги", "Нет бумаги", "Мало тонера", "Нет тонера", "Открыта крышка",
    "Замятие", "Не в сети", "Требуется обслуживание", "Нет входного лотка",
    "Нет выходного лотка", "Расходник отсутствует", "Выходной лоток почти полон",
    "Выходной лоток полон", "Входной лоток пуст", "Требуется профилактика",
)
COLORS = {
    "black": "black", "черный": "black", "чёрный": "black",
    "cyan": "cyan", "голубой": "cyan",
    "magenta": "magenta", "пурпурный": "magenta",
    "yellow": "yellow", "желтый": "yellow", "жёлтый": "yellow",
}


@dataclass
class Result:
    data: dict | None
    response_at: str | None = None


def number(binding):
    if binding and isinstance(binding[1], int):
        return binding[1]
    return None


def display_string(binding):
    if binding and binding[0] == 4 and binding[1].strip(b"\x00 \t\r\n"):
        return binding[1].decode("utf-8", errors="replace")
    return None


def row_id(index):
    return ".".join(map(str, index))


def error_flags(client):
    walk = client.walk(ERRORS)
    if not walk.complete or not walk.rows:
        return None
    active = set()
    raw = {}
    for index, (tag, value) in walk.rows.items():
        if tag != 4 or not value:
            return None
        raw[row_id(index)] = value.hex()
        active.update(offset * 8 + bit for offset, octet in enumerate(value)
                      for bit in range(8) if octet & (128 >> bit))
    return {"bits": sorted(active), "raw": raw}


def counters(client):
    units = client.walk(MARKER_UNIT)
    values = client.walk(MARKER_COUNT)
    if not units.complete or not values.complete:
        return None
    rows = {}
    for index, binding in sorted(values.rows.items()):
        count = number(binding)
        unit = number(units.rows.get(index))
        if count is not None and count >= 0:
            rows[row_id(index)] = {"value": count, "unit": unit}
    return rows or None


def remaining(unit, capacity, level):
    if level is None or level < 0:
        return None
    if unit == 19:
        return level if level <= 100 else None
    if level == 0:
        return 0
    if capacity is not None and capacity > 0 and level <= capacity:
        return round(100 * level / capacity, 1)
    return None


def supplies(client):
    fields = {column: client.walk((*SUPPLIES, column)) for column in (3, 6, 7, 8, 9)}
    if not all(walk.complete for walk in fields.values()):
        return None
    indices = set().union(*(walk.rows for walk in fields.values()))
    if not indices:
        return None
    color_values = {}
    if fields[3].rows:
        color_values = client.walk(COLOR_VALUE).rows
    authenticity = client.device.originality
    flags = client.walk(authenticity.oid).rows if authenticity else {}
    rows = {}
    for index in sorted(indices):
        color_index = number(fields[3].rows.get(index))
        color_name = display_string(color_values.get((*index[:-1], color_index)))
        description = display_string(fields[6].rows.get(index))
        unit = number(fields[7].rows.get(index))
        capacity = number(fields[8].rows.get(index))
        level = number(fields[9].rows.get(index))
        flag = flags.get(index)
        non_original = (flag is not None and flag[0] == 2 and
                        flag[1] == authenticity.non_original_value) if authenticity else False
        rows[row_id(index)] = {
            "description": description,
            "color": COLORS.get(color_name.strip().casefold()) if color_name else None,
            "color_name": color_name,
            "color_index": color_index,
            "unit": unit,
            "capacity": capacity,
            "level": level,
            "percent": remaining(unit, capacity, level),
            "originality_code": number(flag),
            "non_original": True if non_original else None,
        }
    return rows


GROUPS = {"status": error_flags, "counters": counters, "supplies": supplies}


class Scheduler:
    def __init__(self, settings, store, stopping):
        self.settings = settings
        self.store = store
        self.stopping = stopping

    def poll(self, device, group):
        from .storage import utc_now

        response_at = None

        def record_response():
            nonlocal response_at
            response_at = utc_now()

        client = Client(device, self.settings.timeout, self.settings.retries,
                        record_response, self.stopping)
        try:
            attempted = utc_now()
            self.store.attempt(device.id, group, attempted)
            data = GROUPS[group](client)
            if not self.stopping.is_set():
                self.store.record(device.id, group, attempted, Result(data, response_at))
        except Exception:
            logging.error("Сбой обработки опроса устройства %s (%s)", device.id, group)
        return time.monotonic()

    def run(self):
        intervals = {"status": self.settings.status_interval,
                     "counters": self.settings.readings_interval,
                     "supplies": self.settings.readings_interval}
        due = {device.id: dict.fromkeys(GROUPS, 0.0) for device in self.settings.devices}
        running = {}
        with ThreadPoolExecutor(max_workers=min(len(self.settings.devices), 12),
                                thread_name_prefix="printer") as workers:
            while not self.stopping.is_set():
                now = time.monotonic()
                delay = 0.1 if running else 60
                for device in self.settings.devices:
                    scheduled = due[device.id]
                    if device.id in running:
                        group, poll = running[device.id]
                        if not poll.done():
                            continue
                        scheduled[group] = poll.result() + intervals[group]
                        del running[device.id]
                    group = min(scheduled, key=scheduled.get)
                    if scheduled[group] <= now:
                        running[device.id] = (group, workers.submit(self.poll, device, group))
                        delay = 0.1
                    else:
                        delay = min(delay, scheduled[group] - now)
                self.stopping.wait(delay)
            for _, poll in running.values():
                poll.cancel()
