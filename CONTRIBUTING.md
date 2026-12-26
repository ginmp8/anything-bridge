# Contributing

Anything Bridge is an early prototype. Read the [README](README.md), [architecture](docs/architecture.md), [threat model](docs/threat-model.md), and [acceptance evidence](docs/acceptance-matrix.md) before changing runtime behavior. Planned roadmap items are not available features.

## Development setup

Use a .NET 10 SDK accepted by [global.json](global.json). The projects target .NET 10. The CI workflow uses the .NET 10 SDK on Windows, Ubuntu, and macOS runners.

From the repository root, run the same source checks as CI:

```sh
dotnet restore AnythingBridge.slnx --locked-mode
dotnet build AnythingBridge.slnx --no-restore --configuration Release
dotnet run --project tests/AnythingBridge.Tests --no-build --configuration Release
```

The test program uses local fixtures, temporary files, and loopback transports. It does not require a GitHub login. Report the exact commands and results you ran, including any skipped checks. A passing fixture suite does not demonstrate a live GitHub operation, agent-host compatibility, or clean-machine acceptance.

For a change to the packaged executable, run the native packaging smoke check. It uses Python 3 and writes the archive and checksum file under `artifacts/`.

```sh
python .github/scripts/package-smoke.py
```

On Linux or macOS, use `python3` if that is the Python 3 command. The script publishes for the host runtime, creates and extracts an archive, checks that the runtime is self-contained, and runs the extracted CLI's `--help`. It does not exercise a live integration. See the [acceptance matrix](docs/acceptance-matrix.md) for the current CI evidence and its limits.

## Changes and review

Keep each change focused. Explain the behavior changed, why it is needed, which checks you ran, the platforms involved, and any known gaps. Update user-facing documentation when a supported command, input, output, or limitation changes. Do not describe a planned command as implemented.

For runtime changes, preserve the boundaries in the [threat model](docs/threat-model.md). In particular:

- Discovery and manifests record local inventory. They do not establish publisher trust or grant execution.
- Help output and offline adapter inventories are untrusted input for review. They do not authorize tools.
- A new operation needs a typed request and response, explicit scope and authorization, a fixed executor, and tests for allowed and denied paths.
- The current MCP operation is fixed to one configured GitHub.com repository. Requests cannot select a different repository.
- Stdio trusts its local launcher. HTTP stays on literal IPv4 loopback and requires operator-provisioned credentials.
- Do not add arbitrary command execution, external network access, or broader transport exposure as an incidental part of a change.

Keep automated tests independent of live accounts and external targets. For authorization changes, include a positive case and relevant denial cases. Do not use real credentials in tests, fixtures, logs, or example output.

## Integration authoring

The only live integration operation in this snapshot is fixed, read-only GitHub repository metadata through the local GitHub CLI. The OpenAPI and .NET SDK features read supplied data into offline inventories. They do not generate adapters or MCP tools. There is no generic integration-authoring interface yet.

For a proposed operation, describe its exact input and output, permitted scope, authorization source, fixed execution path, and denial behavior. Keep discovery and metadata review separate from execution. Follow the typed request, explicit authorization, fixed executor, and allowed-and-denied test pattern in the [architecture](docs/architecture.md). Do not describe an inventory as a working integration.

## Dependencies and licensing

Keep runtime dependencies small. Package versions are centrally declared in [Directory.Packages.props](Directory.Packages.props), and project lock files are checked in. For a dependency change, explain its purpose and scope, review its license and notices, update the central declaration and affected lock files, and confirm that locked restore succeeds. Do not add a dependency that silently expands the supported execution or network surface.

The repository is licensed under the [MIT License](LICENSE). Preserve existing notices. Review and document applicable third-party license and attribution requirements when adding or updating dependencies.

## Questions and support

Use GitHub issues for non-sensitive questions, reproducible bugs, and feature proposals. Include the commit, operating system, relevant command, and redacted output when useful. Remove tokens, account data, private paths, and other secrets before posting. No response time or supported-version commitment is published.

For a suspected security issue, follow [SECURITY.md](SECURITY.md). Do not include vulnerability details in a public issue or pull request.

## Releases

This repository does not publish release notes, a release schedule, a supported-version policy, or a release process. GitHub Actions artifacts are short-lived CI outputs. They are not a promise of a supported or production-ready release.
