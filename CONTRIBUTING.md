# Contributing

Russian translation of the README: [docs/ru.md](docs/ru.md).

Field Network Assistant (VMVFNA) is developed by VMV Systems. Reports of problems and results of tests on real
equipment are especially welcome.

The project is under the MIT License ([LICENSE](LICENSE)). Contributions are accepted on those terms. Before preparing
a code change, write to <max@vmvsys.net> or open an issue.

## Reporting a problem

State the version from the window title, the Windows version and processor, the interface type, the steps, what you
expected and what happened. Attach screenshots or `%LOCALAPPDATA%\VMVFNA\logs\app.log` **after removing** addresses,
names, serial numbers and anything that identifies a customer network. Never attach passwords, community strings,
packet captures or site exports. Security problems: [SECURITY.md](SECURITY.md).

## Building and testing

Requires the .NET SDK named in [global.json](global.json). Everything except the Windows project's behaviour can be
built and tested on Windows, Linux and macOS.

```bash
dotnet build FieldNetworkAssistant.slnx -c Release
dotnet test tests/FieldNetworkAssistant.Core.Tests -c Release
dotnet test tests/FieldNetworkAssistant.App.Tests -c Release
```

Windows integration tests change the network configuration of the machine and run only with `FNA_IT=1`; use a test
machine. See [builds and CI](docs/en/ci.md) and [architecture](docs/en/architecture.md).

## Rules for changes

- Warnings are errors. Put logic into `Core` behind interfaces and test it without hardware.
- Everything that talks to devices is read-only by default and starts only on a user action. No default credentials, no
  password guessing, no secrets in files, logs or reports.
- Never present a guess as a fact: show the source and confidence.
- Every user-visible text is English in the code and needs a Russian translation in
  `src/FieldNetworkAssistant.Core/Localization/Russian.cs`.
- A new dependency needs a licence check and an entry in [dependencies](docs/en/dependencies.md); no paid or
  non-redistributable components.
- Update the documentation in both languages.
- Never commit customer data, captures, screenshots of real networks or credentials. Test data uses documentation
  addresses and invented names.
- Report only tests that were actually run, and say on what.
