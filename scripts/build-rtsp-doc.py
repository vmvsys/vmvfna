#!/usr/bin/env python3
"""Writes docs/RTSP_VENDOR_PATHS.md and docs/ru/RTSP_VENDOR_PATHS.md from data/rtsp-paths.json."""
import json
import pathlib

ROOT = pathlib.Path(__file__).resolve().parent.parent

TEXT = {
    "en": {
        "title": "# RTSP paths by manufacturer",
        "other": "[Русский](ru/RTSP_VENDOR_PATHS.md)",
        "intro": (
            "Generated from [data/rtsp-paths.json](../data/rtsp-paths.json); edit that file and run "
            "`python3 scripts/build-rtsp-doc.py`. Sources were read on {verified}.\n\n"
            "A documented path is not a promise that a particular device offers it: firmware, device settings and the "
            "model decide. ONVIF, where the device supports it, gives the address the device itself reports. None of "
            "these paths has been verified on physical equipment by this project.\n\n"
            "`{{channel}}` is the channel number in the path, `{{channel2}}` the same with two digits."
        ),
        "columns": "| Stream | Path |\n|---|---|",
        "types": "Device types", "port": "Default port", "first": "First channel in the path", "confidence": "Confidence",
        "notes": "Notes", "sources": "Sources", "official": "manufacturer", "unofficial": "**unofficial**",
        "extend": (
            "## Adding paths\n\nPlace a file named `rtsp-paths.json` with the same structure in the application data "
            "folder. Its manufacturers are added to the built-in ones; a profile with a known `id` replaces the built-in "
            "profile. Every profile needs at least one source. Paths must start with `/` and cannot contain spaces or `@`."
        ),
        "missing": (
            "## What is not covered\n\nNo official document was found for Tiandy and Provision-ISR; their entries are "
            "community reports. The Hanwha Vision support pages refused automated access, so their format was taken from "
            "search engine excerpts and is marked with medium confidence. Cameras of other manufacturers: use ONVIF or "
            "enter the address from the device's documentation."
        ),
    },
    "ru": {
        "title": "# Пути RTSP по производителям",
        "other": "[English](../RTSP_VENDOR_PATHS.md)",
        "intro": (
            "Создано из [data/rtsp-paths.json](../../data/rtsp-paths.json): измените этот файл и выполните "
            "`python3 scripts/build-rtsp-doc.py`. Источники прочитаны {verified}.\n\n"
            "Документированный путь не гарантирует, что конкретное устройство его поддерживает: это зависит от прошивки, "
            "настроек и модели. ONVIF, если устройство его поддерживает, сообщает адрес самого устройства. Ни один из этих "
            "путей не проверялся проектом на физическом оборудовании.\n\n"
            "`{{channel}}` — номер канала в пути, `{{channel2}}` — он же двумя цифрами."
        ),
        "columns": "| Поток | Путь |\n|---|---|",
        "types": "Типы устройств", "port": "Порт по умолчанию", "first": "Номер первого канала в пути", "confidence": "Достоверность",
        "notes": "Примечания", "sources": "Источники", "official": "производитель", "unofficial": "**неофициальный**",
        "extend": (
            "## Добавление путей\n\nПоместите файл `rtsp-paths.json` той же структуры в папку данных приложения. Его "
            "производители добавляются к встроенным; профиль с известным `id` заменяет встроенный. Каждому профилю нужен "
            "хотя бы один источник. Путь начинается с `/` и не содержит пробелов и `@`."
        ),
        "missing": (
            "## Что не охвачено\n\nОфициальные документы для Tiandy и Provision-ISR не найдены: их записи — сведения "
            "пользователей. Страницы поддержки Hanwha Vision отклонили автоматический доступ, поэтому формат взят из "
            "фрагментов поисковой выдачи и отмечен средней достоверностью. Для камер других производителей используйте "
            "ONVIF или адрес из документации устройства."
        ),
    },
}
CONFIDENCE = {"ru": {"high": "высокая", "medium": "средняя", "low": "низкая"}}
TYPES = {"ru": {"camera": "камера", "recorder": "регистратор", "encoder": "кодер"}}
STREAMS = {"ru": {"main": "основной", "sub": "дополнительный", "third": "третий"}}


def render(data, language):
    t = TEXT[language]
    lines = [t["title"], "", t["other"], "", t["intro"].format(verified=data["verified"]), ""]
    for maker in data["manufacturers"]:
        lines += [f"## {maker['name']}", ""]
        for profile in maker["profiles"]:
            lines += [f"### {profile['family']}", "", t["columns"]]
            for stream in profile["streams"]:
                name = STREAMS.get(language, {}).get(stream["id"], stream["id"])
                path = stream["path"].replace("|", "\\|")
                lines.append(f"| {name} | `{path}` |")
            types = ", ".join(TYPES.get(language, {}).get(v, v) for v in profile["deviceTypes"])
            lines += ["", f"- {t['types']}: {types}", f"- {t['port']}: {profile.get('port', 554)}"]
            if "firstChannel" in profile:
                lines.append(f"- {t['first']}: {profile['firstChannel']}")
            lines.append(f"- {t['confidence']}: {CONFIDENCE.get(language, {}).get(profile['confidence'], profile['confidence'])}")
            note = profile.get("notesRu" if language == "ru" else "notesEn")
            if note:
                lines.append(f"- {t['notes']}: {note}")
            lines.append(f"- {t['sources']}:")
            for source in profile["sources"]:
                kind = t["official"] if source["official"] else t["unofficial"]
                date = f", {source['date']}" if source.get("date") else ""
                lines.append(f"  - [{source['title']}]({source['url']}) — {source['publisher']} ({kind}{date})")
            lines.append("")
    lines += [t["missing"], "", t["extend"], ""]
    return "\n".join(lines)


def main():
    data = json.loads((ROOT / "data" / "rtsp-paths.json").read_text(encoding="utf-8"))
    for language, target in (("en", ROOT / "docs" / "RTSP_VENDOR_PATHS.md"), ("ru", ROOT / "docs" / "ru" / "RTSP_VENDOR_PATHS.md")):
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(render(data, language), encoding="utf-8")
        print("written", target.relative_to(ROOT))


if __name__ == "__main__":
    main()
