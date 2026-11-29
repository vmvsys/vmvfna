# Зависимости и лицензии

Версии проверены 29.11.2026. `dotnet list package --vulnerable --include-transitive` известных уязвимостей не нашёл (по данным источников NuGet на эту дату). Исполняемые файлы собираются для win-x64 и win-arm64 из одних и тех же компонентов.

## Входят в исполняемый файл

| Компонент | Версия | Лицензия | Назначение |
|---|---|---|---|
| .NET Runtime (self-contained, win-x64 / win-arm64) | 10.0.15 | MIT | среда выполнения |
| Avalonia (включая Desktop, Win32, Skia, HarfBuzz, Themes.Fluent, Remote.Protocol и платформенные модули X11, FreeDesktop, FreeDesktop.AtSpi, Native) | 12.1.6 | MIT | интерфейс |
| Avalonia.Controls.DataGrid | 12.1.2 | MIT | таблицы |
| Avalonia.Angle.Windows.Natives (ANGLE) | 2.1.27548.20260419 | BSD-3-Clause | отрисовка через DirectX |
| SkiaSharp и native Win32 (Skia) | 3.119.4 | MIT (Skia - BSD-3-Clause) | 2D-графика |
| HarfBuzzSharp и native Win32 (HarfBuzz) | 8.3.1.3 | MIT (HarfBuzz - "Old MIT") | форматирование текста |
| MicroCom.Runtime | 0.11.6 | MIT | COM-взаимодействие Avalonia |
| Tmds.DBus.Protocol | 0.94.1 | MIT | зависимость Linux-модуля Avalonia.Desktop |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | MVVM |
| PDFsharp, PDFsharp-MigraDoc | **6.2.4** (закреплена) | MIT | PDF-отчёты |
| System.Security.Cryptography.Pkcs | 10.0.15 | MIT | зависимость PDFsharp; поднята с 8.0.1, у которой есть опубликованные уязвимости |
| Microsoft.Extensions.Logging.Abstractions, DependencyInjection.Abstractions | 8.0.3 / 8.0.2 | MIT | зависимости PDFsharp |
| Шрифт Noto Sans (Regular, Bold) | из репозитория notofonts, 28.11.2026 | SIL Open Font License 1.1 | встроен для PDF с кириллицей |

**Не обновляйте PDFsharp-MigraDoc выше 6.2.x без пересмотра лицензии:** начиная с 6.5.0 пакеты распространяются под **AGPL-3.0**.

Полные тексты лицензий - в `THIRD-PARTY-NOTICES.txt` рядом с exe (формируется `scripts/build-notices.py`).

Wi-Fi (сведения, сканирование, подключение по сохранённому профилю) - через системную `wlanapi.dll` (Native Wifi API); переключение DHCP и статических настроек - через системный `netsh.exe`; разбор маяков и графики написаны в самой программе. Новых сторонних библиотек не добавлено.

## Только для сборки и тестов

| Компонент | Версия | Лицензия |
|---|---|---|
| Avalonia.BuildServices | 11.3.2 | MIT |
| Avalonia.Headless, Avalonia.Headless.XUnit | 12.1.6 | MIT |
| xunit.v3 | 3.2.2 | Apache-2.0 |
| xunit.runner.visualstudio | 3.1.5 | Apache-2.0 |
| Microsoft.NET.Test.Sdk | 18.11.1 | MIT |
| Lextm.SharpSnmpLib (только тесты, в программу не входит) | 12.5.7 | MIT |
| Inno Setup (сборка установщика) | 6.7.1 | лицензия Inno Setup: бесплатно, в том числе для коммерческого применения; авторы **просят** коммерческих пользователей купить лицензию ([подробности](https://jrsoftware.org/isorder.php)) |

## База производителей MAC

`data/oui.tsv.gz` собрана 28.11.2026 из открытых списков IEEE Registration Authority (MA-L, MA-M, MA-S, IAB): 59 147 записей. Пересборка: `python3 scripts/build-oui.py`.

**Про лицензию:** IEEE свободно публикует эти списки для скачивания, но явной лицензии на распространение копии на своих страницах загрузки, насколько удалось найти, не указывает. Дистрибутивы Linux (пакет `ieee-data` в Debian) распространяют те же файлы. Для личного и внутреннего использования это обычная практика; перед коммерческим распространением программы уточните условия у IEEE или удалите встроенную базу и загружайте её из настроек. Без базы программа работает и показывает только MAC.

## Диагностика этапа 2: без сторонних библиотек

| Инструмент | Использовано |
|---|---|
| Инспектор DHCP | `GetAdaptersInfo`, значения клиента DHCP в реестре; обновление - `IpRenewAddress` |
| Таблица маршрутов | `GetIpForwardTable2`, `GetIpInterfaceEntry` |
| Трассировка | `IcmpSendEcho2Ex` с ограничением TTL (без прав администратора и сырых сокетов) |
| Поиск ONVIF | сокеты UDP, WS-Discovery 2005/04, разбор XML средствами .NET без DTD |
| Клиент ONVIF | `HttpClient`, WS-Security UsernameToken (digest), HTTP Digest |
| Проверка RTSP | сокеты TCP, собственный разбор RTSP 1.0 и SDP |
| Проверка прихода видео | сокеты TCP и UDP, подсчёт заголовков RTP |
| SNMP v2c и v3 | сокеты UDP, собственное кодирование BER, шифрование и HMAC средствами .NET |
| Поиск UPnP | сокеты UDP (SSDP), `HttpClient`, разбор XML средствами .NET без DTD |
| Сохранённые пароли | диспетчер учётных данных Windows (`CredWrite`/`CredRead`) |

Для SNMP есть готовая библиотека SharpSnmpLib (MIT); программе нужны только запросы чтения, поэтому в неё включена собственная реализация, а библиотека служит в тестах независимой второй стороной.

Рассматривались готовые библиотеки ONVIF и RTSP; для нескольких читающих запросов они приносят больше кода и зависимостей, чем пользы, а контроль над тем, куда уходят пароли, проще в собственном коде.

## Что сознательно не используется

| Компонент | Причина |
|---|---|
| Npcap / WinPcap, SharpPcap | нужен драйвер ядра; бесплатный Npcap нельзя распространять вместе с программой; для задач MVP хватает IP Helper API |
| ArpLookup и подобные обёртки | это тот же `SendARP`, проще вызвать напрямую |
| Файл `manuf` из Wireshark, база Nmap | лицензии (GPL / NPSL) накладывают дополнительные обязательства |
| SQLite, внешние библиотеки логирования и DI | объём данных мал, хватает JSON и небольшого собственного кода |
| QuestPDF | бесплатная лицензия ограничена по выручке организации |
| PDFsharp-MigraDoc 6.5+ | AGPL-3.0 |
