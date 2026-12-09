# RTSP paths by manufacturer

[Russian](ru/RTSP_VENDOR_PATHS.md)

Generated from [data/rtsp-paths.json](../data/rtsp-paths.json); edit that file and run `python3 scripts/build-rtsp-doc.py`. Sources were read on 2026-11-30.

A documented path is not a promise that a particular device offers it: firmware, device settings and the model decide. ONVIF, where the device supports it, gives the address the device itself reports. None of these paths has been verified on physical equipment by this project.

`{channel}` is the channel number in the path, `{channel2}` the same with two digits.

## Hikvision

### IPC, NVR, DVR, encoders

| Stream | Path |
|---|---|
| main | `/Streaming/Channels/{channel}01` |
| sub | `/Streaming/Channels/{channel}02` |

- Device types: camera, recorder, encoder
- Default port: 554
- First channel in the path: 1
- Confidence: high
- Notes: The path ends with the channel number followed by the stream number (01 main, 02 sub). The camera article shows channel 1, the recorder article channels 17 and 19. The support article also mentions port 10554 for access with authentication; check the RTSP port set on the device.
- Sources:
  - [How do I get my RTSP stream?](https://supportusa.hikvision.com/support/solutions/articles/17000129064-how-do-i-get-my-rtsp-stream-) - Hikvision support portal (manufacturer, 2025-10-30)
  - [RTSP stream from a camera](https://supportusa.hikvision.com/support/solutions/articles/17000129022-do-you-have-an-example-showing-the-format-for-getting-a-rtsp-stream-from-a-camera-) - Hikvision support portal (manufacturer, 2022-10-21)
  - [RTSP stream from a NVR/DVR](https://supportusa.hikvision.com/support/solutions/articles/17000129024-do-you-have-an-example-showing-the-format-for-getting-a-rtsp-stream-from-a-nvr-dvr-) - Hikvision support portal (manufacturer, 2022-10-21)

## Dahua

### IPC, NVR, XVR, video servers

| Stream | Path |
|---|---|
| main | `/cam/realmonitor?channel={channel}&subtype=0` |
| sub | `/cam/realmonitor?channel={channel}&subtype=1` |

- Device types: camera, recorder, encoder
- Default port: 554
- First channel in the path: 1
- Confidence: high
- Notes: Channel numbering starts at 1. The manual describes a video server; Dahua manuals for other device families show the same format.
- Sources:
  - [Dahua Network Video Server User's Manual V1.1.1](https://www.dahuasecurity.com/asset/upload/uploads/soft/20181107/Dahua-Network-Video-Server-Users-Manual-V1.1.1.pdf) - Dahua Technology (manufacturer, 2018-11-07)

### models with a second extra stream

| Stream | Path |
|---|---|
| third | `/cam/realmonitor?channel={channel}&subtype=2` |

- Device types: camera
- Default port: 554
- First channel in the path: 1
- Confidence: low
- Notes: Extra stream 2 is described by a community wiki, not by an official document that was checked.
- Sources:
  - [RTSP via VLC](https://dahuawiki.com/Remote_Access/RTSP_via_VLC) - DahuaWiki (community) (**unofficial**, 2019-07-24)

## Uniview

### common and fisheye cameras

| Stream | Path |
|---|---|
| main | `/media/video1` |
| sub | `/media/video2` |
| third | `/media/video3` |

- Device types: camera
- Default port: 554
- Confidence: high
- Notes: Fisheye cameras use video4 to video7 for the four PTZ views and video8 for the panorama.
- Sources:
  - [How to Get a Uniview Camera's RTSP Stream? V1.1](https://www.uniview.com/res/202310/26/20231026_1890310_How%20to%20Get%20a%20Uniview%20Camera's%20RTSP%20Stream_974039_168459_0.pdf) - Uniview (manufacturer, 2023-09-26)

### dual-lens cameras, second (PTZ) lens

| Stream | Path |
|---|---|
| main | `/media2/video1` |
| sub | `/media2/video2` |
| third | `/media2/video3` |

- Device types: camera
- Default port: 554
- Confidence: high
- Notes: The first lens uses the common camera paths.
- Sources:
  - [How to Get a Uniview Camera's RTSP Stream? V1.1](https://www.uniview.com/res/202310/26/20231026_1890310_How%20to%20Get%20a%20Uniview%20Camera's%20RTSP%20Stream_974039_168459_0.pdf) - Uniview (manufacturer, 2023-09-26)

### NVR

| Stream | Path |
|---|---|
| main | `/unicast/c{channel}/s0/live` |
| sub | `/unicast/c{channel}/s1/live` |

- Device types: recorder
- Default port: 554
- First channel in the path: 1
- Confidence: high
- Notes: c1 is the first channel; s0 is the main stream, s1 the sub stream.
- Sources:
  - [How to Get the URLs for Uniview IPC and NVR? V1.1](https://www.uniview.com/res/202310/26/20231026_1890323_How%20to%20Get%20the%20URLs%20for%20Uniview%20IPC%20and%20NVR_975509_168459_0.pdf) - Uniview (manufacturer, 2023-09-26)

## Axis

### AXIS cameras and video encoders

| Stream | Path |
|---|---|
| main | `/axis-media/media.amp?camera={channel}` |

- Device types: camera, encoder
- Default port: 554
- First channel in the path: 1
- Confidence: high
- Notes: There are no fixed main and sub paths: parameters such as videocodec, resolution or streamprofile select what is sent. The camera parameter selects the video source on products with several.
- Sources:
  - [RTSP endpoints](https://developer.axis.com/video-streaming-and-recording/video-streaming/reference/rtsp-endpoints/) - Axis Communications developer documentation (manufacturer)
  - [Stream with RTSP](https://developer.axis.com/video-streaming-and-recording/video-streaming/how-to-guides/rtsp/) - Axis Communications developer documentation (manufacturer)

## Hanwha Vision (Samsung Wisenet)

### single-sensor IP cameras

| Stream | Path |
|---|---|
| profile1 | `/profile1/media.smp` |
| profile2 | `/profile2/media.smp` |

- Device types: camera
- Default port: 554
- Confidence: medium
- Notes: Which resolution and codec a profile number carries is set on the camera. The official page refused automated access; the format was read from a search engine excerpt of it.
- Sources:
  - [What are the RTSP URLs of Hanwha Devices?](https://support.hanwhavision.com/hc/en-001/articles/47257361792659-What-are-the-RTSP-URLs-of-Hanwha-Devices) - Hanwha Vision support (manufacturer)

### multi-sensor cameras and encoders

| Stream | Path |
|---|---|
| profile2 | `/{channel}/profile2/media.smp` |

- Device types: camera, encoder
- Default port: 554
- First channel in the path: 0
- Confidence: medium
- Notes: Sensor numbering in the path starts at 0. Read from a search engine excerpt of the official page.
- Sources:
  - [What are the RTSP URLs of Hanwha Devices?](https://support.hanwhavision.com/hc/en-001/articles/47257361792659-What-are-the-RTSP-URLs-of-Hanwha-Devices) - Hanwha Vision support (manufacturer)

### NVR, DVR

| Stream | Path |
|---|---|
| main | `/LiveChannel/{channel}/media.smp` |

- Device types: recorder
- Default port: 554
- First channel in the path: 0
- Confidence: medium
- Notes: Channel numbering in the path starts at 0. The RTSP port is set on the recorder. Read from a search engine excerpt of the official page.
- Sources:
  - [What are the RTSP URLs of Hanwha Devices?](https://support.hanwhavision.com/hc/en-001/articles/47257361792659-What-are-the-RTSP-URLs-of-Hanwha-Devices) - Hanwha Vision support (manufacturer)

## Bosch

### BVIP IP cameras and encoders

| Stream | Path |
|---|---|
| main | `/?line={channel}&inst=1` |
| sub | `/?line={channel}&inst=2` |

- Device types: camera, encoder
- Default port: 554
- First channel in the path: 1
- Confidence: medium
- Notes: inst selects the stream and line the video input, both counted from 1. The article documents the parameters; the combination should be confirmed on the device. Some parameters depend on the firmware.
- Sources:
  - [How is RTSP usage supported with Bosch VIP devices?](https://knowledge.keenfinity-group.com/video-systems/article/how-is-rtsp-usage-supported-with-bosch-vip-devices) - KEENFINITY Group knowledge base (manufacturer)

### FLEXIDOME 3100i

| Stream | Path |
|---|---|
| sub | `/inst=2` |

- Device types: camera
- Default port: 554
- Confidence: medium
- Notes: The article gives the second stream of this model without a question mark.
- Sources:
  - [How can I retrieve the 2nd stream RTSP URL of the FLEXIDOME 3100i?](https://knowledge.keenfinity-group.com/video-systems/article/how-can-i-retrieve-the-2nd-stream-rtsp-url-of-the-) - KEENFINITY Group knowledge base (manufacturer)

## VIVOTEK

### network cameras (default access names)

| Stream | Path |
|---|---|
| main | `/live.sdp` |
| sub | `/live2.sdp` |
| third | `/live3.sdp` |

- Device types: camera
- Default port: 554
- Confidence: medium
- Notes: Access names can be changed on the camera and the number of streams depends on the model. Read from a copy of the manufacturer's manual on another site; live2.sdp and live3.sdp from a search engine excerpt of the command reference.
- Sources:
  - [VIVOTEK FD8167 User Manual, page 83 (copy)](https://www.manualslib.com/manual/910786/Vivotek-Fd8167.html?page=83) - ManualsLib (third-party host) (**unofficial**)

## TP-Link (VIGI, Tapo)

### VIGI cameras

| Stream | Path |
|---|---|
| main | `/stream1` |
| sub | `/stream2` |

- Device types: camera
- Default port: 554
- Confidence: high
- Notes: The account is the camera account created in the VIGI app.
- Sources:
  - [How to View VIGI Camera on PC Through RTSP Stream (FAQ 3718)](https://www.tp-link.com/en/support/faq/3718/) - TP-Link (manufacturer, 2026-09-15)

### Tapo cameras (wide-angle or only lens)

| Stream | Path |
|---|---|
| main | `/stream1` |
| sub | `/stream2` |

- Device types: camera
- Default port: 554
- Confidence: high
- Notes: A camera account created in the Tapo app is required. Most battery models do not offer RTSP.
- Sources:
  - [Tapo Camera ONVIF and RTSP Common Questions (FAQ 4465)](https://www.tp-link.com/support/faq/4465/) - TP-Link (manufacturer, 2026-07-01)

### Tapo dual-lens cameras, telephoto lens (for example C246D, C840)

| Stream | Path |
|---|---|
| main | `/stream6` |
| sub | `/stream7` |

- Device types: camera
- Default port: 554
- Confidence: high
- Notes: A camera account created in the Tapo app is required.
- Sources:
  - [Tapo Camera ONVIF and RTSP Common Questions (FAQ 4465)](https://www.tp-link.com/support/faq/4465/) - TP-Link (manufacturer, 2026-07-01)

## Reolink

### cameras, NVR, Home Hub (not battery models, E1, Lumus, add-on cameras)

| Stream | Path |
|---|---|
| main | `/Preview_{channel2}_main` |
| sub | `/Preview_{channel2}_sub` |

- Device types: camera, recorder
- Default port: 554
- First channel in the path: 1
- Confidence: high
- Notes: A single camera is channel 01. On a recorder or hub the number in the path counts from 1.
- Sources:
  - [Introduction to RTSP](https://support.reolink.com/hc/en-us/articles/900000630706-Introduction-to-RTSP/) - Reolink support (manufacturer)

### earlier firmware (H.264)

| Stream | Path |
|---|---|
| main | `/h264Preview_{channel2}_main` |
| sub | `/h264Preview_{channel2}_sub` |

- Device types: camera, recorder
- Default port: 554
- First channel in the path: 1
- Confidence: low
- Notes: Form used in posts of the manufacturer's community forum.
- Sources:
  - [RTSP URLs (forum topic)](https://community.reolink.com/topic/1182/rtsp-urls) - Reolink community forum (**unofficial**)

## Milesight

### IP cameras

| Stream | Path |
|---|---|
| main | `/main` |
| sub | `/sub` |
| third | `/third` |

- Device types: camera
- Default port: 554
- Confidence: high
- Sources:
  - [User manual, 8.2.1.3 RTSP](https://www.milesight.com/support/download/document-center/ipc-series/ai/en/user-manual/rtsp.html) - Milesight (manufacturer, 2024)

### fisheye cameras in multi-channel mode

| Stream | Path |
|---|---|
| channel1 | `/main` |
| channel2 | `/sub` |
| channel3 | `/third` |
| channel4 | `/fourth` |
| channel5 | `/fifth` |

- Device types: camera
- Default port: 554
- Confidence: high
- Notes: In multi-channel mode each path is one view.
- Sources:
  - [Fisheye user manual, RTSP](https://www.milesight.com/support/download/document-center/ipc-series/fisheye/en/user-manual/rtsp.html) - Milesight (manufacturer, 2024)

## Tiandy

### reported by users for single models

| Stream | Path |
|---|---|
| candidate1 | `/11` |
| candidate2 | `/h264_stream` |
| candidate3 | `/live3.sdp` |
| candidate4 | `/0` |

- Device types: camera
- Default port: 554
- Confidence: low
- Notes: No official document with RTSP paths was found. These are crowd-sourced reports; prefer ONVIF.
- Sources:
  - [Tiandy camera URLs](https://www.ispyconnect.com/camera/tiandy) - iSpyConnect (community) (**unofficial**, 2026-06-09)

## Provision-ISR

### reported by users for single models

| Stream | Path |
|---|---|
| candidate1 | `/profile1` |
| candidate2 | `/profile3` |
| candidate3 | `/tcp/av0_0` |
| candidate4 | `/11` |

- Device types: camera
- Default port: 554
- Confidence: low
- Notes: No official document with RTSP paths was found. These are crowd-sourced reports; prefer ONVIF.
- Sources:
  - [Provision camera URLs](https://www.ispyconnect.com/camera/provision) - iSpyConnect (community) (**unofficial**, 2026-06-09)

## What is not covered

No official document was found for Tiandy and Provision-ISR; their entries are community reports. The Hanwha Vision support pages refused automated access, so their format was taken from search engine excerpts and is marked with medium confidence. Cameras of other manufacturers: use ONVIF or enter the address from the device's documentation.

## Adding paths

Place a file named `rtsp-paths.json` with the same structure in the application data folder. Its manufacturers are added to the built-in ones; a profile with a known `id` replaces the built-in profile. Every profile needs at least one source. Paths must start with `/` and cannot contain spaces or `@`.
