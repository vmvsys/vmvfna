# Security

[Документация на русском](README.ru.md)

## Reporting a vulnerability

Write to **<max@vmvsys.net>** with the subject "VMVFNA security". Please do not open a public issue. Include the
version, the Windows version, a description, steps to reproduce and the effect. Do not send real credentials or
customer network data. You will be asked for details if needed; please allow time for a fix before publishing.

Only the latest release is maintained.

## Design

- The interface runs with normal rights; an elevated helper starts only for operations that need it and verifies its
  caller and every request.
- Secrets are stored only in Windows Credential Manager, or kept in memory. They are not written to settings, logs,
  reports, exports or the command line of other programs.
- Reading of switches and cameras is read-only. The program has no default credentials and does not guess them.
- Data from the network is size-limited and treated as untrusted.
- There is no telemetry and no automatic update check. The program connects only to the devices and networks you work
  with; the manufacturer database is downloaded from the IEEE only when you ask.

Русский: об уязвимостях сообщайте на <max@vmvsys.net> с темой «VMVFNA security», не создавая открытый issue.
