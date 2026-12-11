from collections import defaultdict
from datetime import date, datetime, time, timedelta, timezone
from zoneinfo import ZoneInfo


MOSCOW = ZoneInfo("Europe/Moscow")


def date_range(params):
    today = datetime.now(MOSCOW).date()
    start = date.fromisoformat(params.get("from", [(today - timedelta(days=29)).isoformat()])[0])
    end = date.fromisoformat(params.get("to", [today.isoformat()])[0])
    if start > end:
        raise ValueError("Начало периода должно быть раньше окончания или совпадать с ним")
    first = datetime.combine(start, time.min, MOSCOW).astimezone(timezone.utc)
    last = datetime.combine(end + timedelta(days=1), time.min, MOSCOW).astimezone(timezone.utc)
    return start.isoformat(), end.isoformat(), first.isoformat(), last.isoformat()


def summarize(readings):
    """Суммировать прирост отдельно для каждого маркера и единицы."""
    previous = {}
    totals = defaultdict(lambda: {"delta": 0, "first": None, "last": None})
    history = []
    for row in readings:
        row = dict(row)
        row["value"] = int(row["value"])
        marker, unit, value, stamp = (row[key] for key in ("marker", "unit", "value", "sampled_at"))
        old = previous.get(marker)
        key = marker, unit
        total = totals[key]
        row["change"] = None
        if old is not None:
            if old["unit"] != unit:
                row["change"] = "Сменилась единица измерения"
            elif value < old["value"]:
                row["change"] = "Счётчик уменьшился"
            elif unit is not None:
                total["delta"] += value - old["value"]
                total["first"] = total["first"] or old["sampled_at"]
                total["last"] = stamp
        history.append(row)
        previous[marker] = row
    return totals, list(reversed(history))
