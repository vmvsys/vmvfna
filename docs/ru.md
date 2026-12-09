# Field Network Assistant (VMVFNA)

Перевод [README](../README.md) и заметок к текущему выпуску. Подробные руководства на русском лежат в [docs/ru/](ru/).

Программа для Windows 11 (x64 и ARM64) для работы в сети объекта. Она держит выбранный интерфейс (Ethernet, USB-Ethernet или Wi-Fi) сразу в нескольких подсетях IPv4, не отключая DHCP, находит устройства, читает коммутаторы, строит схему сети, записывает пакеты и формирует отчёты.

Издатель: VMV Systems, <https://vmvsys.net>, <max@vmvsys.net>

## Требования

- Для запуска: Windows 11, x64 или ARM64. Программа также запускается на Windows 10 версии 2004; эта версия не проверялась.
- Для сборки: .NET SDK из [global.json](../global.json).
- Для установщика и переносного архива: Windows, Inno Setup 6 и Python. Подробности в [docs/en/ci.md](en/ci.md).
- Отдельная среда .NET не нужна. Драйвер не нужен. Npcap необязателен и в состав не входит; без него захват пакетов идёт средствами Windows.

## Сборка

```bash
dotnet build FieldNetworkAssistant.slnx -c Release
dotnet test tests/FieldNetworkAssistant.Core.Tests -c Release
dotnet test tests/FieldNetworkAssistant.App.Tests -c Release
```

В Windows:

```powershell
./scripts/package.ps1 -Output "$pwd/out" -BuildNumber (git log -1 --format=%cd --date=format:%d%m%y%H%M)
```

Для ARM64 та же команда с `-Runtime win-arm64` и тем же номером сборки. Версия - это время сборки в виде `DDMMYYHHmm`.

## Состав выпуска

| Файл | Содержимое |
|---|---|
| `VMVFNA-Setup-<версия>.exe` | установщик, x64 |
| `VMVFNA-Portable-<версия>.zip` | переносной исполняемый файл, x64 |
| `VMVFNA-Setup-<версия>-arm64.exe` | установщик, ARM64 |
| `VMVFNA-Portable-<версия>-arm64.zip` | переносной исполняемый файл, ARM64 |

Переносной архив содержит `VMVFNA.exe`, `THIRD-PARTY-NOTICES.txt`, README и этот перевод. Установщик кладёт программу в `C:\Program Files\VMVFNA`. Файлы не подписаны, поэтому SmartScreen может предупредить. Сверьте SHA-256 с опубликованным рядом с выпуском.

## Документация

- [Руководство пользователя](ru/user-guide.md)
- [Установка и обновление](ru/installation.md)
- [Сборка и CI](ru/ci.md)
- [Известные ограничения](ru/known-limitations.md)
- [Безопасность](../SECURITY.md)

## Лицензия

MIT. © 2026 VMV Systems. Текст: [LICENSE](../LICENSE). Сторонние компоненты сохраняют свои лицензии ([список](ru/dependencies.md)). Noto Sans остаётся под SIL Open Font License. Список производителей IEEE - публичный список; IEEE не заявляет на него авторских прав. Тексты лицензий поставляются в `THIRD-PARTY-NOTICES.txt`.

## Безопасность

Об уязвимостях пишите на <max@vmvsys.net> с темой «VMVFNA security». Открытый issue не создавайте.

## Заметки к выпуску 0112262121

Field Network Assistant (VMVFNA) 0112262121 для Windows 11, x64 и ARM64. Издатель: VMV Systems, https://vmvsys.net, max@vmvsys.net

Английский текст: [.github/release-notes.md](../.github/release-notes.md).

| Файл | Содержимое |
|---|---|
| `VMVFNA-Setup-0112262121.exe` | установщик, x64 |
| `VMVFNA-Portable-0112262121.zip` | переносная версия, x64 |
| `VMVFNA-Setup-0112262121-arm64.exe` | установщик, ARM64 |
| `VMVFNA-Portable-0112262121-arm64.zip` | переносная версия, ARM64 |

Автономная сборка: среда .NET и драйвер не требуются. Файлы не подписаны.

Изменения относительно 0112260037: плитка на каждый интерфейс на странице обзора; показ пакетов во время захвата через монитор пакетов Windows; справочник портов TCP и UDP и запросы по известным протоколам без пароля и community; обнаружение SNMPv3 и подбор алгоритмов только с введёнными учётными данными, без подбора пароля; шлюз на схеме сверху, связь помечена как предположительная.

Перед обновлением скопируйте `%LOCALAPPDATA%\VMVFNA`. Возврат на 0112260037 удаляет профили портов с записями UDP.

Проверено на виртуальной машине Windows Server 2025 x64: интерфейс 31/31, самопроверка установленной программы 59/59, установщик 14/14, обновление с 3011262236 9/9, интерфейс после обновления 32/32. Подробности: [отчёт](TEST_REPORT.md) и [полный текст выпуска](ru/release-notes-0112262121.md).

Не проверено: файлы ARM64 (собраны, не запускались), обновление с 0112260037, Windows 11 на физических адаптерах и Wi-Fi, UDP и SNMP на настоящих устройствах, Npcap в Windows, применение сетевых настроек профиля и восстановление копии на другом компьютере.
