# Contributing to tlbx

Contributions are welcome. This document explains how to report issues, discuss ideas, build locally, and submit pull requests.

## Contributor License Agreement (CLA)

**All contributions require CLA acceptance.**

By submitting a pull request, you agree to the terms of our [Contributor License Agreement](CLA.md). This grants the project owner rights to relicense your contribution under dual-licensing: the public repository stays open source under **AGPL-3.0**, while commercial licenses are offered to organizations that need non-AGPL terms or commercial support.

No separate signature is required — submitting a PR implies acceptance.

## How to Contribute

### Questions & Ideas

Use [GitHub Discussions](https://github.com/tlbx-ai/tlbx/discussions) for questions, setup help, workflow feedback, and open-ended proposals.

### Reporting Issues

- Search existing issues and discussions first to avoid duplicates
- Include reproduction steps, expected behavior, and actual behavior
- Include host OS/architecture, browser/client, and tlbx version
- Report vulnerabilities privately through [GitHub private vulnerability reporting](https://github.com/tlbx-ai/tlbx/security/advisories/new) ([SECURITY.md](../SECURITY.md)), never in a public issue

### Pull Requests

1. Fork the repository and create a feature branch from `dev` (`git checkout -b fix/your-change`)
   *(Docs-only updates may target `main` or `dev`.)*
2. Keep changes focused and minimal
3. Verify the build and affected checks:
   - Server build: `dotnet build src/Ai.Tlbx.Ade.Server/Ai.Tlbx.Ade.Server.csproj`
   - Unit tests (when changing server logic): `dotnet test src/Ai.Tlbx.Ade.Server.UnitTests/Ai.Tlbx.Ade.Server.UnitTests.csproj`
   - Frontend checks (when changing `src/ts` or `src/static`): `npm run typecheck && npm run lint` inside `src/Ai.Tlbx.Ade.Server`
4. Open a pull request against `dev` and note what you verified locally (and what you could not verify, such as another OS)

### Code Style

**C#:**
- Allman brace style (opening brace on new line)
- 4 spaces indentation
- `_camelCase` for private fields
- Explicit access modifiers
- Minimal comments (only for non-obvious logic)

**TypeScript:**
- K&R brace style (opening brace on same line)
- 2 spaces indentation
- Single quotes for strings
- Semicolons required

## Development Setup

**Prerequisites:**
- [.NET 11 SDK](https://dotnet.microsoft.com/download) (`11.0.100+`)
- Node.js (`26.12+` / npm `12.2+`) for TypeScript bundling and frontend checks

```bash
git clone https://github.com/tlbx-ai/tlbx.git
cd tlbx
dotnet build src/Ai.Tlbx.Ade.Server/Ai.Tlbx.Ade.Server.csproj
```

For frontend changes:

```bash
cd src/Ai.Tlbx.Ade.Server
npm ci
npm run typecheck && npm run lint
```

## Community

- [GitHub Discussions](https://github.com/tlbx-ai/tlbx/discussions) — Q&A, workflows, and feedback
- [Issues](https://github.com/tlbx-ai/tlbx/issues) — reproducible bugs and tracked work
- [@spaceMonster on X](https://x.com/spaceMonster) — development updates
