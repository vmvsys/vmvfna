# Licensing

[Русский](../ru/licensing.md)

## Current state

© 2026 VMV Systems. The repository contains **no licence file**, so all rights are reserved: nobody else may legally
reuse, change or redistribute the code. This stays so until the owner decides otherwise. The choice below is a
recommendation, not a decision and not legal advice.

## Options for a public repository

| Option | Others may | Obligations for them | Suits when |
|---|---|---|---|
| No licence (source visible) | read and fork on GitHub only | - | the code is shown but not given away |
| Source-available (for example PolyForm Noncommercial 1.0.0) | use and change for non-commercial purposes | keep notices | commercial use should stay with VMV Systems |
| MIT | anything, including closed commercial products | keep the copyright notice | maximum adoption |
| Apache-2.0 | anything, including closed commercial products | keep notices, state changes; includes a patent grant and protects the trademark | permissive with more legal clarity |
| GPL-3.0 | anything, but distributed derivatives must publish their source under GPL | copyleft | derivatives must stay open |

## Recommendation

- If other people should be able to use and improve the program: **Apache-2.0**. It is compatible with all bundled
  components (MIT, BSD-3-Clause, OFL 1.1) and states that the names "VMV Systems", "Field Network Assistant" and
  "VMVFNA" are not licensed.
- If the publication is only to show the product and commercial rights matter: **keep no licence**, or choose a
  source-available licence after legal advice.

## Before publishing

1. Decide the licence; add `LICENSE` and, for Apache-2.0, `NOTICE`.
2. Third-party components keep their own licences; `THIRD-PARTY-NOTICES.txt` must travel with the binaries. Keep
   PDFsharp-MigraDoc on 6.2.x (later versions are AGPL-3.0).
3. Confirm the terms for the bundled IEEE manufacturer list or remove it ([dependencies](dependencies.md)).
4. Npcap must not be added to the repository or the packages.
5. Inno Setup: its authors ask commercial users to buy a licence.
6. Contributions: state in `CONTRIBUTING.md` under which terms they are accepted once a licence exists.
7. Consider publishing a repository with a fresh history, so that earlier commit data does not become public.
