import re
from datetime import datetime
from html import escape
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from ipaddress import IPv4Address
from pathlib import Path
from urllib.parse import parse_qs, urlencode, urlsplit

from . import APP_NAME
from .collect import ERROR_NAMES
from .history import MOSCOW, date_range, summarize


STATIC = Path(__file__).with_name("static")
ASSETS = {
    "/station.css": "text/css; charset=utf-8",
    "/printer.svg": "image/svg+xml",
}
SECTIONS = {
    "status": "Состояние устройства",
    "supplies": "Расходные материалы",
    "counters": "Счётчики печати",
}
CONNECTIONS = {
    "waiting": "Ожидание опроса",
    "online": "Устройство доступно",
    "stale": "Нет ответа на последнюю проверку",
    "offline": "Нет связи",
}
COLORS = {
    "black": "Чёрный тонер", "cyan": "Голубой тонер",
    "magenta": "Пурпурный тонер", "yellow": "Жёлтый тонер",
}
OUTCOMES = {"ok": "Получены данные", "unavailable": "Нет данных", "no_reply": "Не получен ответ"}


def h(value):
    return escape(str(value), quote=True)


def path(device_id, view="status"):
    return "/?" + urlencode({"device": device_id, "view": view})


def stamp(value):
    if not value:
        return "—"
    local = datetime.fromisoformat(value).astimezone(MOSCOW)
    return local.strftime("%d.%m.%Y, %H:%M:%S")


def fmt(number):
    return format(number, ",").replace(",", "\u202f")


def fmt_count(value, unit):
    count = fmt(value)
    if unit == 7:
        word = "отпечатков"
        if not 11 <= value % 100 <= 14:
            word = {1: "отпечаток", 2: "отпечатка", 3: "отпечатка", 4: "отпечатка"}.get(value % 10, word)
        return f"{count} {word}"
    return f"{count} · {unit_label(unit)}"


def unit_label(unit):
    return {7: "отпечатки", 8: "листы", None: "единица неизвестна"}.get(unit, f"код единицы {unit}")


def known(value):
    return "—" if value is None else h(value)


def table(headers, rows, css="", sort=None):
    if sort is None:
        head = "".join(f'<th scope="col">{h(name)}</th>' for name in headers)
    else:
        head = "".join(sort_header(key, name, first_direction, sort)
                       for key, name, first_direction in headers)
    body = "".join("<tr>" + "".join(f"<td>{cell}</td>" for cell in row) + "</tr>" for row in rows)
    return f'<div class="table-wrap"><table class="{css}"><thead><tr>{head}</tr></thead><tbody>{body}</tbody></table></div>'


def nav_link(label, href, active=False):
    current = ' aria-current="page"' if active else ""
    return f'<a href="{h(href)}"{current}>{h(label)}</a>'


def natural_name(value):
    return tuple(int(part) if index % 2 else part
                 for index, part in enumerate(re.split(r"(\d+)", value.casefold())))


def numeric_ip(device):
    return int(IPv4Address(device["host"]))


CONNECTION_ORDER = {"offline": 0, "stale": 1, "waiting": 2, "online": 3}
DEVICE_COLUMNS = {
    "name": ("Устройство", "asc", lambda row: natural_name(row["name"])),
    "model": ("Модель", "asc", lambda row: row["model"].casefold()),
    "ip": ("IP-адрес", "asc", numeric_ip),
    "location": ("Место", "asc", lambda row: row["location"].casefold()),
    "connection": ("Связь", "asc", lambda row: CONNECTION_ORDER[row["connection"]]),
    "last": ("Последний ответ, МСК", "desc", lambda row: datetime.fromisoformat(row["response_at"])),
}


def device_sort(params):
    key = params.get("sort", ["name"])[0]
    if key in DEVICE_COLUMNS:
        direction = params.get("dir", [DEVICE_COLUMNS[key][1]])[0]
        if direction in ("asc", "desc"):
            return key, direction
    return "name", "asc"


def sort_header(key, label, first_direction, sort):
    active = key == sort[0]
    direction = sort[1]
    next_direction = {"asc": "desc", "desc": "asc"}[direction] if active else first_direction
    href = h("/?" + urlencode({"sort": key, "dir": next_direction}))
    marker, aria = "", ""
    if active:
        arrow, state = ("↑", "ascending") if direction == "asc" else ("↓", "descending")
        marker = f' <span aria-hidden="true">{arrow}</span>'
        aria = f' aria-sort="{state}"'
    return f'<th scope="col"{aria}><a href="{href}">{h(label)}{marker}</a></th>'


def sorted_devices(devices, sort):
    key, direction = sort
    ordered = sorted(devices, key=lambda row: (numeric_ip(row), row["id"]))
    missing = []
    if key == "last":
        missing = [row for row in ordered if not row["response_at"]]
        ordered = [row for row in ordered if row["response_at"]]
    return sorted(ordered, key=DEVICE_COLUMNS[key][2], reverse=direction == "desc") + missing


def device_list(devices, params):
    sort = device_sort(params)
    rows = [
        (nav_link(row["name"], path(row["id"])), h(row["model"]), h(row["host"]), h(row["location"]),
         connection_status(row["connection"]), stamp(row["response_at"]))
        for row in sorted_devices(devices, sort)
    ]
    headers = [(key, label, direction) for key, (label, direction, _) in DEVICE_COLUMNS.items()]
    return table(headers, rows, "device-list", sort=sort)


def layout(title, content, device=None, view=None):
    page_title = APP_NAME
    heading = ""
    navigation = ""
    sidebar = ""
    if device is not None:
        page_title = f"{device['name']} — {APP_NAME}"
        heading = f"""
<div class="device-model">{h(device['model'])}</div>
<div class="device-meta">{h(device['name'])} <span>·</span> {h(device['host'])} <span>·</span> {h(device['location'])}</div>"""
        top = "".join((
            nav_link("Сведения", path(device["id"]), view in SECTIONS),
            nav_link("Журнал событий", path(device["id"], "events"), view == "events"),
        ))
        navigation = f'<div class="nav-band"><nav class="shell" aria-label="Разделы устройства">{top}</nav></div>'
        if view in SECTIONS:
            links = "".join(nav_link(label, path(device["id"], key), view == key)
                            for key, label in SECTIONS.items())
            sidebar = f'<aside><nav aria-label="Сведения об устройстве">{links}</nav></aside>'
        workspace = "workspace has-side" if sidebar else "workspace"
        main = f"<main><h1>{h(title)}</h1>{content}</main>"
    else:
        workspace = "workspace inventory"
        main = f'<main aria-label="{h(title)}">{content}</main>'
    return f"""<!doctype html>
<html lang="ru"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>{h(page_title)}</title><link rel="stylesheet" href="/station.css">
<link rel="icon" href="/printer.svg" type="image/svg+xml"></head>
<body><header class="masthead"><div class="shell"><a class="brand" href="/"><img class="brand-icon"
src="/printer.svg" alt="" width="36" height="36">{APP_NAME}</a>{heading}</div></header>
{navigation}
<div class="shell {workspace}">{sidebar}{main}</div>
</body></html>"""


def section(title, content):
    return f'<section><h2>{h(title)}</h2>{content}</section>'


def group_note(poll, device):
    if not poll or not poll["outcome"]:
        return '<p class="notice">Ожидание опроса</p>'
    state = "" if poll["outcome"] == "ok" else f'{OUTCOMES[poll["outcome"]]}. '
    if poll["success_at"]:
        old = state or device["connection"] in ("stale", "offline")
        label = "Показания устарели. Последнее чтение" if old else "Последнее чтение"
        return f'<p class="notice">{state}{label} · {stamp(poll["success_at"])} МСК</p>'
    return f'<p class="notice">{state or "Нет данных"}</p>'


def connection_status(connection):
    return f'<strong class="connection {connection}">{CONNECTIONS[connection]}</strong>'


def status_summary(device, poll, events):
    status = "Ожидание опроса"
    if poll and poll["outcome"]:
        status = {"ok": "Активных стандартных ошибок нет", "unavailable": "Нет данных",
                  "no_reply": "Нет данных · предыдущее состояние устарело"}[poll["outcome"]]
        if poll["outcome"] == "ok" and (poll["data"] or {}).get("bits"):
            status = "МФУ сообщает об ошибках"
    bits = [event for event in events if event["code"].startswith("bit:")]
    listing = ""
    if bits:
        listing = "<ul class='errors'>" + "".join(
            f'<li><strong>{h(event["name"])}</strong> · обнаружено {stamp(event["opened_at"])} МСК</li>'
            for event in bits
        ) + "</ul>"
    last = stamp(device["response_at"])
    last = f"{last} МСК" if device["response_at"] else last
    return f"""<section class="summary" aria-label="Состояние связи и ошибки">
<div><span class="label">Связь</span>{connection_status(device["connection"])}</div>
<div><span class="label">Последний ответ</span><strong>{last}</strong></div>
<div class="error-summary"><span class="label">Стандартные ошибки</span><strong>{status}</strong>{listing}</div>
</section>"""


def supply_table(poll, device, diagnostics=False):
    note = group_note(poll, device)
    rows = (poll or {}).get("data") or {}
    detail = []
    output = []
    for index, row in rows.items():
        color = row.get("color")
        label = COLORS.get(color, "Расходник")
        if len(rows) > 1:
            label += f" · {index}"
        description = row.get("description")
        name = f"<strong>{h(label)}</strong>"
        if description:
            name += f'<span class="sub-label">Описание от устройства</span><span>{h(description)}</span>'
        if row.get("non_original") is True:
            name += '<span class="tag">Неоригинальный картридж</span>'
        percent = row["percent"]
        level = "Уровень неизвестен"
        if percent is not None:
            value = f"{percent:g}"
            text = "0%" if percent == 0 else f"≈{value.replace('.', ',')}%"
            meter_color = color if color in COLORS else "neutral"
            level = (f'<span class="level"><meter class="{meter_color}" min="0" max="100" '
                     f'value="{value}" aria-label="{h(label)}"></meter><strong>{text}</strong></span>')
        output.append((name, level))
        detail.append((h(index), known(row.get("color_name")), known(row.get("unit")),
                       known(row.get("capacity")), known(row.get("level"))))
    raw = ""
    if diagnostics and detail:
        raw = '<details><summary>Исходные значения SNMP</summary>' + table(
            ("Индекс", "Цвет от устройства", "Код единицы", "Ёмкость", "Уровень"), detail) + "</details>"
    return (table(("Расходный материал", "Остаток"), output, "supplies-table") if output else "") + note + raw


def count_table(poll, device):
    rows = (poll or {}).get("data") or {}
    header = ("Показатель", "Всего")
    body = []
    for index, row in rows.items():
        label = "Главный счётчик" if len(rows) == 1 else f"Маркер {index}"
        body.append((h(label), f'<strong>{h(fmt_count(row["value"], row["unit"]))}</strong>'))
    return (table(header, body, "counts-table") if body else "") + group_note(poll, device)


def diagnostic_table(polls):
    rows = [(h(SECTIONS[group]), stamp(poll["attempted_at"]), stamp(poll["response_at"]),
             stamp(poll["success_at"]), OUTCOMES.get(poll["outcome"], "Ожидание опроса"))
            for group, poll in polls.items()]
    if not rows:
        return ""
    status = polls.get("status", {}).get("data") or {}
    raw = status.get("raw", {})
    unknown = ", ".join(str(bit) for bit in status.get("bits", []) if bit >= len(ERROR_NAMES))
    unknown_note = f'<p class="notice">Неизвестные биты · {unknown}</p>' if unknown else ""
    flags = ", ".join(f"{h(index)} · {h(value)}" for index, value in raw.items()) or "—"
    return ('<details><summary>Диагностика опроса</summary>'
            + table(("Группа", "Попытка, МСК", "Ответ, МСК", "Успешное чтение, МСК", "Результат"), rows)
            + f'<p class="notice">Последние прочитанные флаги, HEX · {flags}</p>' + unknown_note + "</details>")


def history_panel(store, db, device, params):
    try:
        start, end, lower, upper = date_range(params)
        totals, history = summarize(store.counter_history(db, device["id"], lower, upper))
        message = ""
    except (ValueError, OverflowError):
        start = end = ""
        totals, history = {}, []
        message = '<p class="notice">Укажите корректные даты начала и окончания периода.</p>'
    form = f"""<form method="get" class="period">
<input type="hidden" name="device" value="{h(device['id'])}"><input type="hidden" name="view" value="counters">
<label>С <input type="date" name="from" required value="{h(start)}"></label>
<label>По <input type="date" name="to" required value="{h(end)}"></label><button>Показать</button>
</form>"""
    summary = table(("Маркер", "Единица", "Прирост", "Первый использованный замер", "Последний использованный замер"), [
        (h(marker), h(unit_label(unit)), fmt(total["delta"]) if total["first"] else "Недостаточно данных",
         stamp(total["first"]), stamp(total["last"])) for (marker, unit), total in totals.items()
    ]) if totals else '<p class="notice">За выбранный период замеров нет.</p>'
    samples = table(("Замер, МСК", "Маркер", "Показание", "Единица", "Разрыв истории"), [
        (stamp(row["sampled_at"]), h(row["marker"]), fmt(row["value"]), h(unit_label(row["unit"])),
         h(row["change"] or "—")) for row in history
    ]) if history else ""
    note = ('<p class="history-note">История накапливается с момента подключения устройства. '
            'При каждом успешном опросе сохраняются показание счётчика и время замера.</p>')
    return section("История показаний", note + form + (message or summary + samples))


class Server(ThreadingHTTPServer):
    daemon_threads = True

    def __init__(self, settings, store):
        self.store = store
        self.ids = tuple(device.id for device in settings.devices)
        self.timeout = 0.3
        super().__init__((settings.host, settings.port), Handler)

    def get_request(self):
        client, address = super().get_request()
        client.settimeout(4)
        return client, address


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def send_content(self, status, content_type, body):
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("X-Content-Type-Options", "nosniff")
        self.send_header("Content-Security-Policy", "default-src 'none'; style-src 'self'; img-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'")
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(body)

    def do_GET(self):
        try:
            url = urlsplit(self.path)
            if url.path in ASSETS:
                self.send_content(200, ASSETS[url.path], (STATIC / url.path[1:]).read_bytes())
                return
            if url.path != "/":
                self.send_error(404)
                return
            params = parse_qs(url.query, keep_blank_values=True, max_num_fields=16)
            view = params.get("view", ["status" if params.get("device", [""])[0] else "devices"])[0]
            device_id = params.get("device", [self.server.ids[0]])[0]
            titles = SECTIONS | {"devices": "Устройства", "events": "Журнал событий"}
            if view not in titles or (view != "devices" and device_id not in self.server.ids):
                self.send_error(404)
                return
            html = self.render(view, device_id, titles[view], params)
            self.send_content(200, "text/html; charset=utf-8", html.encode("utf-8"))
        except (BrokenPipeError, ConnectionResetError, TimeoutError):
            return
        except ValueError:
            self.send_error(400)

    do_HEAD = do_GET

    def render(self, view, device_id, title, params):
        store = self.server.store
        with store.connect(read=True) as db:
            if view == "devices":
                devices = [store.device(db, item) for item in self.server.ids]
                return layout(title, device_list(devices, params))

            device = store.device(db, device_id)
            if view == "events":
                rows = [(h(event["name"]), h(event["code"]), stamp(event["opened_at"]),
                         stamp(event["closed_at"]) if event["closed_at"] else "Открыто")
                        for event in store.events(db, device_id)]
                content = (table(("Событие", "Код", "Обнаружено", "Снятие подтверждено"), rows)
                           if rows else '<p class="notice">Событий пока нет.</p>')
                content += '<p class="notice">Время указано по Москве. Короткие события между опросами могут остаться незамеченными.</p>'
            else:
                polls = store.polls(db, device_id)
                if view == "status":
                    content = status_summary(device, polls.get("status"), store.events(db, device_id, active=True))
                    content += section(SECTIONS["supplies"], supply_table(polls.get("supplies"), device))
                    content += section(SECTIONS["counters"], count_table(polls.get("counters"), device))
                    content += diagnostic_table(polls)
                elif view == "supplies":
                    content = supply_table(polls.get("supplies"), device, diagnostics=True)
                else:
                    content = '<p class="history-note">Накопительный счётчик ведёт принтер.</p>'
                    content += count_table(polls.get("counters"), device)
                    content += history_panel(store, db, device, params)
            return layout(title, content, device, view)
