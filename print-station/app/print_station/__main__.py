import argparse
import fcntl
import logging
import os
import signal
import socket
import sqlite3
import sys
import tempfile
from contextlib import closing
from pathlib import Path
from threading import Event, Thread

from . import APP_NAME, __version__
from .collect import Scheduler
from .config import COMMUNITY_PLACEHOLDER, load
from .storage import Store
from .web import Server


def backup(source, destination):
    destination = Path(destination)
    if destination.exists() or destination.is_symlink():
        raise ValueError("Файл резервной копии уже существует")
    fd, temporary = tempfile.mkstemp(prefix=".print-station-", dir=destination.parent)
    os.close(fd)
    try:
        with closing(sqlite3.connect(source.as_uri() + "?mode=ro", uri=True)) as origin:
            with closing(sqlite3.connect(temporary)) as target:
                origin.backup(target)
                if target.execute("PRAGMA quick_check").fetchone()[0] != "ok":
                    raise ValueError("SQLite обнаружила ошибку в копии")
        os.link(temporary, destination)
    finally:
        os.unlink(temporary)


def notify_ready():
    address = os.environ.get("NOTIFY_SOCKET")
    if address:
        if address.startswith("@"):
            address = "\0" + address[1:]
        with socket.socket(socket.AF_UNIX, socket.SOCK_DGRAM) as channel:
            channel.sendto(b"READY=1", address)


def serve(settings):
    for device in settings.devices:
        if device.community == COMMUNITY_PLACEHOLDER:
            raise ValueError(f"Укажите группу чтения SNMP для устройства {device.id} в локальной конфигурации")
    store = Store(settings.database)
    stopping = Event()
    for sig in (signal.SIGTERM, signal.SIGINT):
        signal.signal(sig, lambda *_: stopping.set())

    with open(str(settings.database) + ".lock", "a", encoding="ascii") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise ValueError("С базой уже работает другой экземпляр Печатного станка") from None
        try:
            server = Server(settings, store)
        except OSError as error:
            raise ValueError(f"Не удалось открыть HTTP {settings.host}:{settings.port} · {error.strerror}") from None
        with server:
            store.initialize(settings.devices)
            worker = Thread(target=Scheduler(settings, store, stopping).run, name="snmp", daemon=True)
            logging.info("Панель слушает %s:%s. Устройств в конфигурации: %s",
                         settings.host, settings.port, len(settings.devices))
            notify_ready()
            worker.start()
            try:
                while not stopping.is_set():
                    server.handle_request()
            finally:
                stopping.set()
                worker.join()


def main():
    parser = argparse.ArgumentParser(description=APP_NAME)
    parser.add_argument("--version", action="version", version=f"{APP_NAME} {__version__}")
    parser.add_argument("--config", default="/etc/print-station/config.json")
    sub = parser.add_subparsers(dest="command")
    sub.add_parser("check", help="проверить конфигурацию")
    sub.add_parser("serve", help="запустить службу")
    copy = sub.add_parser("backup", help="создать согласованную резервную копию")
    copy.add_argument("destination")
    options = parser.parse_args()
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s")
    try:
        settings = load(options.config)
        if options.command == "check":
            print(f"Конфигурация корректна. HTTP {settings.host}:{settings.port}")
        elif options.command == "backup":
            backup(settings.database, options.destination)
            print("Резервная копия SQLite готова")
        else:
            serve(settings)
    except (ValueError, OSError, sqlite3.Error) as error:
        logging.error("%s", error)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
