from datetime import datetime
from html import escape
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlencode, urlsplit

from .collect import ERROR_NAMES
from .history import MOSCOW, date_range, summarize


STATIC = Path(__file__).with_name("static")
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


def table(headers, rows, css=""):
    head = "".join(f'<th scope="col">{h(name)}</th>' for name in headers)
    body = "".join("<tr>" + "".join(f"<td>{cell}</td>" for cell in row) + "</tr>" for row in rows)
    return f'<div class="table-wrap"><table class="{css}"><thead><tr>{head}</tr></thead><tbody>{body}</tbody></table></div>'


def nav_link(label, href, active=False):
    current = ' aria-current="page"' if active else ""
    return f'<a href="{h(href)}"{current}>{h(label)}</a>'


def layout(device, view, title, content):
    top = "".join((
        nav_link("Устройства", path(device["id"], "devices"), view == "devices"),
        nav_link("Сведения", path(device["id"]), view in SECTIONS),
        nav_link("Журнал событий", path(device["id"], "events"), view == "events"),
    ))
    links = "".join(nav_link(label, path(device["id"], key), view == key)
                    for key, label in SECTIONS.items())
    sidebar = f'<aside><nav aria-label="Сведения об устройстве">{links}</nav></aside>' if view in SECTIONS else ""
    return f"""<!doctype html>
<html lang="ru"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>{h(title)} · Печатный станок</title><link rel="stylesheet" href="/station.css"></head>
<body><header class="masthead"><div class="brand"><span class="brand-icon" aria-hidden="true"></span>Печатный станок</div>
<div class="device-model">{h(device['model'])}</div>
<div class="device-meta">{h(device['name'])} <span>·</span> {h(device['host'])} <span>·</span> {h(device['location'])}</div></header>
<div class="nav-band"><nav aria-label="Главное меню">{top}</nav></div>
<div class="workspace {'has-side' if sidebar else ''}">{sidebar}
<main><h1>{h(title)}</h1>{content}</main></div>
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


def status_summary(device, poll, events):
    connection = device["connection"]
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
<div><span class="label">Связь</span><strong class="connection {connection}">{CONNECTIONS[connection]}</strong></div>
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
    return section("История показаний", form + (message or summary + samples))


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
        self.send_header("Content-Security-Policy", "default-src 'none'; style-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'")
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(body)

    def do_GET(self):
        try:
            url = urlsplit(self.path)
            if url.path == "/station.css":
                self.send_content(200, "text/css; charset=utf-8", (STATIC / "station.css").read_bytes())
                return
            if url.path != "/":
                self.send_error(404)
                return
            params = parse_qs(url.query, max_num_fields=16)
            view = params.get("view", ["status"])[0]
            device_id = params.get("device", [self.server.ids[0]])[0]
            titles = SECTIONS | {"devices": "Устройства", "events": "Журнал событий"}
            if device_id not in self.server.ids or view not in titles:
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
            device = store.device(db, device_id)
            if view == "devices":
                rows = []
                for item in self.server.ids:
                    row = store.device(db, item)
                    link = nav_link(row["name"], path(item))
                    rows.append((link, h(row["model"]), h(row["host"]), h(row["location"]),
                                 CONNECTIONS[row["connection"]], stamp(row["response_at"])))
                content = table(("Устройство", "Модель", "IP-адрес", "Место", "Связь",
                                 "Последний ответ, МСК"), rows, "device-list")
            elif view == "events":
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
                    content = count_table(polls.get("counters"), device)
                    content += history_panel(store, db, device, params)
            return layout(device, view, title, content)
