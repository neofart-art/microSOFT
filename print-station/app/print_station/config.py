import ipaddress
import json
import re
from dataclasses import dataclass, field
from pathlib import Path


COMMUNITY_PLACEHOLDER = "REPLACE_WITH_READ_COMMUNITY"


@dataclass(frozen=True)
class Originality:
    oid: tuple
    non_original_value: int


@dataclass(frozen=True)
class Device:
    id: str
    model: str
    name: str
    location: str
    host: str
    community: str = field(repr=False)
    port: int = 161
    originality: Originality | None = None


@dataclass(frozen=True)
class Settings:
    host: str
    port: int
    database: Path
    status_interval: int
    readings_interval: int
    timeout: float
    retries: int
    devices: tuple


def bounded(value, low, high, label, integer=True):
    types = (int,) if integer else (int, float)
    if type(value) not in types or not low <= value <= high:
        raise ValueError(f"{label} должен быть в диапазоне {low}–{high}")
    return value


def originality(data):
    if data is None:
        return None
    oid = data["column_oid"]
    if not isinstance(oid, str) or not re.fullmatch(r"1\.3\.6\.1\.4\.1(?:\.[0-9]{1,10}){2,24}", oid):
        raise ValueError("Для признака оригинальности укажите числовой OID столбца производителя")
    parts = tuple(map(int, oid.split(".")))
    if any(part > 0xFFFFFFFF for part in parts):
        raise ValueError("Слишком большой компонент OID")
    value = bounded(data["non_original_value"], -(2 ** 31), 2 ** 31 - 1, "Код неоригинального расходника")
    return Originality(parts, value)


def load(path):
    try:
        data = json.loads(Path(path).read_text(encoding="utf-8"))
        web = data["web"]
        poll = data["poll"]
        devices = []
        ids = set()
        for row in data["devices"]:
            device_id = row["id"]
            if not isinstance(device_id, str) or not re.fullmatch(r"[a-zA-Z0-9_-]{1,64}", device_id):
                raise ValueError("ID устройства должен содержать 1–64 символа A–Z, 0–9, _ или -")
            if device_id in ids:
                raise ValueError("Повторяющийся ID устройства")
            ids.add(device_id)
            for key in ("model", "name", "location", "community"):
                if not isinstance(row[key], str) or not row[key].strip():
                    raise ValueError(f"Заполните строковое поле {key}")
            if len(row["community"].encode("utf-8")) > 255:
                raise ValueError("Группа чтения должна занимать не более 255 байт")
            devices.append(Device(device_id, row["model"], row["name"], row["location"],
                                  str(ipaddress.IPv4Address(row["host"])), row["community"],
                                  bounded(row.get("port", 161), 1, 65535, "Порт SNMP"),
                                  originality(row.get("originality"))))
        if not devices:
            raise ValueError("Укажите хотя бы одно устройство")
        database = Path(data["database"])
        if not database.is_absolute():
            raise ValueError("Укажите абсолютный путь к базе")
        return Settings(
            str(ipaddress.IPv4Address(web["host"])),
            bounded(web["port"], 1, 65535, "Порт HTTP"),
            database,
            bounded(poll["status_interval"], 1, 86400, "Интервал связи"),
            bounded(poll["readings_interval"], 1, 86400, "Интервал показаний"),
            bounded(poll["timeout"], 0.1, 10, "Тайм-аут", integer=False),
            bounded(poll["retries"], 0, 3, "Количество повторов"),
            tuple(devices),
        )
    except json.JSONDecodeError as error:
        raise ValueError(f"Ошибка JSON, строка {error.lineno}, столбец {error.colno}") from None
    except (TypeError, KeyError, AttributeError, ipaddress.AddressValueError):
        raise ValueError("Проверьте структуру конфигурации и IPv4-адреса") from None
