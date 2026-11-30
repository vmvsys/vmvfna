# Пути RTSP по производителям

[English](../RTSP_VENDOR_PATHS.md)

Создано из [data/rtsp-paths.json](../../data/rtsp-paths.json): измените этот файл и выполните `python3 scripts/build-rtsp-doc.py`. Источники прочитаны 2026-11-30.

Документированный путь не гарантирует, что конкретное устройство его поддерживает: это зависит от прошивки, настроек и модели. ONVIF, если устройство его поддерживает, сообщает адрес самого устройства. Ни один из этих путей не проверялся проектом на физическом оборудовании.

`{channel}` - номер канала в пути, `{channel2}` - он же двумя цифрами.

## Hikvision

### IPC, NVR, DVR, encoders

| Поток | Путь |
|---|---|
| основной | `/Streaming/Channels/{channel}01` |
| дополнительный | `/Streaming/Channels/{channel}02` |

- Типы устройств: камера, регистратор, кодер
- Порт по умолчанию: 554
- Номер первого канала в пути: 1
- Достоверность: высокая
- Примечания: Путь заканчивается номером канала и номером потока (01 - основной, 02 - дополнительный). В статье для камер приведён канал 1, для регистраторов - каналы 17 и 19. В статье поддержки также упоминается порт 10554 для доступа с аутентификацией; проверьте порт RTSP, заданный на устройстве.
- Источники:
  - [How do I get my RTSP stream?](https://supportusa.hikvision.com/support/solutions/articles/17000129064-how-do-i-get-my-rtsp-stream-) - Hikvision support portal (производитель, 2025-10-30)
  - [RTSP stream from a camera](https://supportusa.hikvision.com/support/solutions/articles/17000129022-do-you-have-an-example-showing-the-format-for-getting-a-rtsp-stream-from-a-camera-) - Hikvision support portal (производитель, 2022-10-21)
  - [RTSP stream from a NVR/DVR](https://supportusa.hikvision.com/support/solutions/articles/17000129024-do-you-have-an-example-showing-the-format-for-getting-a-rtsp-stream-from-a-nvr-dvr-) - Hikvision support portal (производитель, 2022-10-21)

## Dahua

### IPC, NVR, XVR, video servers

| Поток | Путь |
|---|---|
| основной | `/cam/realmonitor?channel={channel}&subtype=0` |
| дополнительный | `/cam/realmonitor?channel={channel}&subtype=1` |

- Типы устройств: камера, регистратор, кодер
- Порт по умолчанию: 554
- Номер первого канала в пути: 1
- Достоверность: высокая
- Примечания: Нумерация каналов начинается с 1. Руководство относится к видеосерверу; тот же формат приведён в руководствах Dahua для других семейств устройств.
- Источники:
  - [Dahua Network Video Server User's Manual V1.1.1](https://www.dahuasecurity.com/asset/upload/uploads/soft/20181107/Dahua-Network-Video-Server-Users-Manual-V1.1.1.pdf) - Dahua Technology (производитель, 2018-11-07)

### models with a second extra stream

| Поток | Путь |
|---|---|
| третий | `/cam/realmonitor?channel={channel}&subtype=2` |

- Типы устройств: камера
- Порт по умолчанию: 554
- Номер первого канала в пути: 1
- Достоверность: низкая
- Примечания: Второй дополнительный поток описан в вики сообщества, а не в проверенном официальном документе.
- Источники:
  - [RTSP via VLC](https://dahuawiki.com/Remote_Access/RTSP_via_VLC) - DahuaWiki (community) (**неофициальный**, 2019-07-24)

## Uniview

### common and fisheye cameras

| Поток | Путь |
|---|---|
| основной | `/media/video1` |
| дополнительный | `/media/video2` |
| третий | `/media/video3` |

- Типы устройств: камера
- Порт по умолчанию: 554
- Достоверность: высокая
- Примечания: Камеры fisheye используют video4-video7 для четырёх PTZ-видов и video8 для панорамы.
- Источники:
  - [How to Get a Uniview Camera's RTSP Stream? V1.1](https://www.uniview.com/res/202310/26/20231026_1890310_How%20to%20Get%20a%20Uniview%20Camera's%20RTSP%20Stream_974039_168459_0.pdf) - Uniview (производитель, 2023-09-26)

### dual-lens cameras, second (PTZ) lens

| Поток | Путь |
|---|---|
| основной | `/media2/video1` |
| дополнительный | `/media2/video2` |
| третий | `/media2/video3` |

- Типы устройств: камера
- Порт по умолчанию: 554
- Достоверность: высокая
- Примечания: Первый объектив использует обычные пути камер.
- Источники:
  - [How to Get a Uniview Camera's RTSP Stream? V1.1](https://www.uniview.com/res/202310/26/20231026_1890310_How%20to%20Get%20a%20Uniview%20Camera's%20RTSP%20Stream_974039_168459_0.pdf) - Uniview (производитель, 2023-09-26)

### NVR

| Поток | Путь |
|---|---|
| основной | `/unicast/c{channel}/s0/live` |
| дополнительный | `/unicast/c{channel}/s1/live` |

- Типы устройств: регистратор
- Порт по умолчанию: 554
- Номер первого канала в пути: 1
- Достоверность: высокая
- Примечания: c1 - первый канал; s0 - основной поток, s1 - дополнительный.
- Источники:
  - [How to Get the URLs for Uniview IPC and NVR? V1.1](https://www.uniview.com/res/202310/26/20231026_1890323_How%20to%20Get%20the%20URLs%20for%20Uniview%20IPC%20and%20NVR_975509_168459_0.pdf) - Uniview (производитель, 2023-09-26)

## Axis

### AXIS cameras and video encoders

| Поток | Путь |
|---|---|
| основной | `/axis-media/media.amp?camera={channel}` |

- Типы устройств: камера, кодер
- Порт по умолчанию: 554
- Номер первого канала в пути: 1
- Достоверность: высокая
- Примечания: Отдельных путей основного и дополнительного потока нет: параметры videocodec, resolution или streamprofile определяют, что передаётся. Параметр camera выбирает видеоисточник на устройствах с несколькими источниками.
- Источники:
  - [RTSP endpoints](https://developer.axis.com/video-streaming-and-recording/video-streaming/reference/rtsp-endpoints/) - Axis Communications developer documentation (производитель)
  - [Stream with RTSP](https://developer.axis.com/video-streaming-and-recording/video-streaming/how-to-guides/rtsp/) - Axis Communications developer documentation (производитель)

## Hanwha Vision (Samsung Wisenet)

### single-sensor IP cameras

| Поток | Путь |
|---|---|
| profile1 | `/profile1/media.smp` |
| profile2 | `/profile2/media.smp` |

- Типы устройств: камера
- Порт по умолчанию: 554
- Достоверность: средняя
- Примечания: Разрешение и кодек каждого номера профиля задаются на камере. Официальная страница отклонила автоматический доступ; формат взят из её фрагмента в поисковой выдаче.
- Источники:
  - [What are the RTSP URLs of Hanwha Devices?](https://support.hanwhavision.com/hc/en-001/articles/47257361792659-What-are-the-RTSP-URLs-of-Hanwha-Devices) - Hanwha Vision support (производитель)

### multi-sensor cameras and encoders

| Поток | Путь |
|---|---|
| profile2 | `/{channel}/profile2/media.smp` |

- Типы устройств: камера, кодер
- Порт по умолчанию: 554
- Номер первого канала в пути: 0
- Достоверность: средняя
- Примечания: Нумерация сенсоров в пути начинается с 0. Взято из фрагмента официальной страницы в поисковой выдаче.
- Источники:
  - [What are the RTSP URLs of Hanwha Devices?](https://support.hanwhavision.com/hc/en-001/articles/47257361792659-What-are-the-RTSP-URLs-of-Hanwha-Devices) - Hanwha Vision support (производитель)

### NVR, DVR

| Поток | Путь |
|---|---|
| основной | `/LiveChannel/{channel}/media.smp` |

- Типы устройств: регистратор
- Порт по умолчанию: 554
- Номер первого канала в пути: 0
- Достоверность: средняя
- Примечания: Нумерация каналов в пути начинается с 0. Порт RTSP задаётся на регистраторе. Взято из фрагмента официальной страницы в поисковой выдаче.
- Источники:
  - [What are the RTSP URLs of Hanwha Devices?](https://support.hanwhavision.com/hc/en-001/articles/47257361792659-What-are-the-RTSP-URLs-of-Hanwha-Devices) - Hanwha Vision support (производитель)

## Bosch

### BVIP IP cameras and encoders

| Поток | Путь |
|---|---|
| основной | `/?line={channel}&inst=1` |
| дополнительный | `/?line={channel}&inst=2` |

- Типы устройств: камера, кодер
- Порт по умолчанию: 554
- Номер первого канала в пути: 1
- Достоверность: средняя
- Примечания: inst выбирает поток, line - видеовход; оба нумеруются с 1. Параметры описаны в статье; их сочетание следует проверить на устройстве. Часть параметров зависит от прошивки.
- Источники:
  - [How is RTSP usage supported with Bosch VIP devices?](https://knowledge.keenfinity-group.com/video-systems/article/how-is-rtsp-usage-supported-with-bosch-vip-devices) - KEENFINITY Group knowledge base (производитель)

### FLEXIDOME 3100i

| Поток | Путь |
|---|---|
| дополнительный | `/inst=2` |

- Типы устройств: камера
- Порт по умолчанию: 554
- Достоверность: средняя
- Примечания: В статье второй поток этой модели приведён без вопросительного знака.
- Источники:
  - [How can I retrieve the 2nd stream RTSP URL of the FLEXIDOME 3100i?](https://knowledge.keenfinity-group.com/video-systems/article/how-can-i-retrieve-the-2nd-stream-rtsp-url-of-the-) - KEENFINITY Group knowledge base (производитель)

## VIVOTEK

### network cameras (default access names)

| Поток | Путь |
|---|---|
| основной | `/live.sdp` |
| дополнительный | `/live2.sdp` |
| третий | `/live3.sdp` |

- Типы устройств: камера
- Порт по умолчанию: 554
- Достоверность: средняя
- Примечания: Имена доступа можно изменить на камере, число потоков зависит от модели. Взято из копии руководства производителя на стороннем сайте; live2.sdp и live3.sdp - из фрагмента справочника команд в поисковой выдаче.
- Источники:
  - [VIVOTEK FD8167 User Manual, page 83 (copy)](https://www.manualslib.com/manual/910786/Vivotek-Fd8167.html?page=83) - ManualsLib (third-party host) (**неофициальный**)

## TP-Link (VIGI, Tapo)

### VIGI cameras

| Поток | Путь |
|---|---|
| основной | `/stream1` |
| дополнительный | `/stream2` |

- Типы устройств: камера
- Порт по умолчанию: 554
- Достоверность: высокая
- Примечания: Используется учётная запись камеры, созданная в приложении VIGI.
- Источники:
  - [How to View VIGI Camera on PC Through RTSP Stream (FAQ 3718)](https://www.tp-link.com/en/support/faq/3718/) - TP-Link (производитель, 2026-09-15)

### Tapo cameras (wide-angle or only lens)

| Поток | Путь |
|---|---|
| основной | `/stream1` |
| дополнительный | `/stream2` |

- Типы устройств: камера
- Порт по умолчанию: 554
- Достоверность: высокая
- Примечания: Требуется учётная запись камеры, созданная в приложении Tapo. Большинство моделей с аккумулятором не поддерживают RTSP.
- Источники:
  - [Tapo Camera ONVIF and RTSP Common Questions (FAQ 4465)](https://www.tp-link.com/support/faq/4465/) - TP-Link (производитель, 2026-07-01)

### Tapo dual-lens cameras, telephoto lens (for example C246D, C840)

| Поток | Путь |
|---|---|
| основной | `/stream6` |
| дополнительный | `/stream7` |

- Типы устройств: камера
- Порт по умолчанию: 554
- Достоверность: высокая
- Примечания: Требуется учётная запись камеры, созданная в приложении Tapo.
- Источники:
  - [Tapo Camera ONVIF and RTSP Common Questions (FAQ 4465)](https://www.tp-link.com/support/faq/4465/) - TP-Link (производитель, 2026-07-01)

## Reolink

### cameras, NVR, Home Hub (not battery models, E1, Lumus, add-on cameras)

| Поток | Путь |
|---|---|
| основной | `/Preview_{channel2}_main` |
| дополнительный | `/Preview_{channel2}_sub` |

- Типы устройств: камера, регистратор
- Порт по умолчанию: 554
- Номер первого канала в пути: 1
- Достоверность: высокая
- Примечания: У одиночной камеры канал 01. На регистраторе или хабе номер в пути отсчитывается с 1.
- Источники:
  - [Introduction to RTSP](https://support.reolink.com/hc/en-us/articles/900000630706-Introduction-to-RTSP/) - Reolink support (производитель)

### earlier firmware (H.264)

| Поток | Путь |
|---|---|
| основной | `/h264Preview_{channel2}_main` |
| дополнительный | `/h264Preview_{channel2}_sub` |

- Типы устройств: камера, регистратор
- Порт по умолчанию: 554
- Номер первого канала в пути: 1
- Достоверность: низкая
- Примечания: Форма из сообщений на форуме сообщества производителя.
- Источники:
  - [RTSP URLs (forum topic)](https://community.reolink.com/topic/1182/rtsp-urls) - Reolink community forum (**неофициальный**)

## Milesight

### IP cameras

| Поток | Путь |
|---|---|
| основной | `/main` |
| дополнительный | `/sub` |
| третий | `/third` |

- Типы устройств: камера
- Порт по умолчанию: 554
- Достоверность: высокая
- Источники:
  - [User manual, 8.2.1.3 RTSP](https://www.milesight.com/support/download/document-center/ipc-series/ai/en/user-manual/rtsp.html) - Milesight (производитель, 2024)

### fisheye cameras in multi-channel mode

| Поток | Путь |
|---|---|
| channel1 | `/main` |
| channel2 | `/sub` |
| channel3 | `/third` |
| channel4 | `/fourth` |
| channel5 | `/fifth` |

- Типы устройств: камера
- Порт по умолчанию: 554
- Достоверность: высокая
- Примечания: В многоканальном режиме каждый путь соответствует одному виду.
- Источники:
  - [Fisheye user manual, RTSP](https://www.milesight.com/support/download/document-center/ipc-series/fisheye/en/user-manual/rtsp.html) - Milesight (производитель, 2024)

## Tiandy

### reported by users for single models

| Поток | Путь |
|---|---|
| candidate1 | `/11` |
| candidate2 | `/h264_stream` |
| candidate3 | `/live3.sdp` |
| candidate4 | `/0` |

- Типы устройств: камера
- Порт по умолчанию: 554
- Достоверность: низкая
- Примечания: Официальный документ с путями RTSP не найден. Это сведения пользователей; предпочтительнее использовать ONVIF.
- Источники:
  - [Tiandy camera URLs](https://www.ispyconnect.com/camera/tiandy) - iSpyConnect (community) (**неофициальный**, 2026-06-09)

## Provision-ISR

### reported by users for single models

| Поток | Путь |
|---|---|
| candidate1 | `/profile1` |
| candidate2 | `/profile3` |
| candidate3 | `/tcp/av0_0` |
| candidate4 | `/11` |

- Типы устройств: камера
- Порт по умолчанию: 554
- Достоверность: низкая
- Примечания: Официальный документ с путями RTSP не найден. Это сведения пользователей; предпочтительнее использовать ONVIF.
- Источники:
  - [Provision camera URLs](https://www.ispyconnect.com/camera/provision) - iSpyConnect (community) (**неофициальный**, 2026-06-09)

## Что не охвачено

Официальные документы для Tiandy и Provision-ISR не найдены: их записи - сведения пользователей. Страницы поддержки Hanwha Vision отклонили автоматический доступ, поэтому формат взят из фрагментов поисковой выдачи и отмечен средней достоверностью. Для камер других производителей используйте ONVIF или адрес из документации устройства.

## Добавление путей

Поместите файл `rtsp-paths.json` той же структуры в папку данных приложения. Его производители добавляются к встроенным; профиль с известным `id` заменяет встроенный. Каждому профилю нужен хотя бы один источник. Путь начинается с `/` и не содержит пробелов и `@`.
