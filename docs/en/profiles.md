# Site profiles

[Русский](../ru/profiles.md)

A profile is everything the program knows about one site. The program works on one profile at a time, and every page
shows the data of that profile.

## Guest profile

The program always starts with an empty **guest profile**: factory settings, no devices, no results. Work in it as
usual. When you close the program or open another profile, it asks whether to **save the guest as a profile**. Without
saving, the guest and its notes and files are deleted.

## Saving and opening

| Action | What happens |
|---|---|
| **Save profile** | the open profile is updated; the guest profile is saved under a name you type |
| **Save as...** | a new profile with the present data, notes and files; work continues in it |
| **Open** | the selected profile replaces everything on screen, then its network setup is offered |
| **New guest profile** | starts over with an empty profile |
| Closing the program | with unsaved changes you are asked: update (or save), do not, or cancel |

Settings, devices and results change in a working copy. They reach the profile only when you save, so a visit can be
given up with **Do not update**. **Notes and files are written to the profile at once.**

If the program ends without the question (a crash, a shutdown of Windows), the unsaved data is there again at the next
start.

## What a profile keeps

Subnets and port profiles, scanner and monitoring settings, the chosen interface, monitored devices, the device list
with your descriptions and notes, saved scans, switches and their tables, SNMP access profiles (passwords stay in
Windows), results of the tools, report choices and the network setup.

Language, start-up options, duplicate detection and the window belong to the program, not to a profile. The option
to start configuration with the program applies to the guest profile it starts with: the factory subnets on the
interface chosen last.

## Network setup of a site

The profile records what you do with the network while it is open: that additional addresses for the selected subnets
were being maintained, and manual IPv4 settings you gave to an interface. When you open the profile, the program lists
what it will change and does it **only after you confirm** (Windows then asks for administrator rights). If the saved
interface does not exist on this computer, the selected one is offered instead. Leaving a profile that set manual
settings offers to return the interface to DHCP.

## Coming back to a site

Open the profile:

- the **network scanner** shows the last saved scan; the next scan marks what appeared, disappeared or changed;
- the **device list**, **switches** and **topology** show what was found;
- a banner on a tool page says what the profile holds from that tool; **Show changes** opens the comparison;
- **Results and changes** lists every target of every tool. Choose two dates to see what is new (green), gone (red)
  and changed (amber). Delays, counters and signal levels are shown but not counted as changes;
- **Scans and comparison** compares two scans in detail and exports the difference.

Results are kept for traceroute, ONVIF, UPnP, RTSP, SNMP, switch tables, switch port search, cable neighbours, Wi-Fi
scans, monitoring (when stopped) and packet captures. The DHCP lease and the routes of the chosen interface are kept
each time the profile is saved. The latest 100 runs per target are kept; an unchanged repeat within four hours is not
stored again.

## Notes and chat

Write notes to yourself, with several files attached: configuration backups, photos, documents. Attach with the button
or drag files from Explorer. Notes can be edited and deleted.

## Files

A file manager for the profile: create folders (for example `Switches\FW`, `Switches\CFG`), add many files or a whole
folder, write a comment for each, rename and delete. **Copy full path** (also in the right-click menu) puts the path on
the clipboard; paste it into the file dialog of a switch or router when restoring its configuration. **Open in
Explorer** shows the folder.

Windows has no comment field for files of any type, so the comment of `core.cfg` is a text file `core.cfg.txt` beside
it. The program reads it, also if you write it by hand; such files are not listed separately.

Packet captures are saved into `Files\Captures` of the open profile.

## History

A readable log of the profile: opened, saved, notes and files added or deleted.

## On disk

Everything is plain files in `%LOCALAPPDATA%\VMVFNA`:

```
Profiles\
  <profile name>\
    Settings\   profile.json, devices.json, infrastructure.json, scans\, results\
    Logs\       history.log
    Chat\       one .txt per note, attachments in a folder of the same name
    Files\      your folders, files and comments
Guest\          notes and files of the unsaved guest profile
Session\        the working copy of the open profile
```

You can read and copy files directly. Do not edit `Session` while the program runs. A profile folder copied by hand
appears as a profile of its own.

## Backup and moving to another computer

**Back up everything...** writes one zip file with all profiles (settings, results, notes, files, empty folders, the
same hierarchy), the program settings and your own definition files. **Restore from backup...** on the new computer
puts them back; the present data is moved to a folder `Before restore ...` and kept, and the program closes: start it
again.

**Passwords are not in a backup.** Windows Credential Manager keeps them for one user on one computer; enter them again
on the new computer. A backup contains your notes, files and configuration backups as they are: keep it as carefully as
those.

## Export of one profile

**Export...** writes the settings, devices, switches and scans of a profile into one JSON file without notes folders,
files or passwords; **Import...** adds it as a new profile. To move a profile with everything, copy its folder or use
the backup.

## Earlier versions

Sites created by earlier versions are copied into profiles at the first start. The first site becomes a profile
("Default site") if it held anything. The old files stay where they were.
