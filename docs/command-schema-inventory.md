# Inventory-only CLI command schemas (#13)

Command schema inventory describes an executable and the help evidence used to
project its command paths, positional arguments, options, and field types. The
version 1 schema records `trust: inventory-only`, `authorization: false`, and
`executionEligible: false`. It is a separate document from the legacy Registry,
the portable inventory manifest v3, scoped catalogs, and scoped grants. It does
not authorize or dispatch a command.

## Reviewed schema registry

Schema files remain explicit inputs and exports. To retain a reviewed schema
across runs, choose an absolute registry file path and explicitly register it
with a stable ID. Registration and update require `--reviewed`; removal
requires `--confirm`. Discovery, listing, inspection, and stale checks never
grant trust or launch a command.

```text
anything command-schema registry register <absolute-registry-file> <stable-id> <absolute-schema-file> --reviewed
anything command-schema registry list <absolute-registry-file>
anything command-schema registry inspect <absolute-registry-file> <stable-id>
anything command-schema registry update <absolute-registry-file> <stable-id> <absolute-schema-file> --reviewed
anything command-schema registry check <absolute-registry-file> <stable-id> <absolute-executable> [version-capture-file]
anything command-schema registry unregister <absolute-registry-file> <stable-id> --confirm
```

IDs are 1–64 ASCII letters, digits, periods, underscores, or hyphens, and must
start with a letter or digit. The version 1 registry stores up to 128 records
in at most 4 MiB. On supported Linux x64/arm64 hosts, registry reads
require identity-checked regular files; final links and special files are rejected
without waiting for a FIFO writer. Missing files retain their existing empty-store
semantics. Each record stores review, registration, and update UTC
timestamps plus the complete validated version 1 inventory-only schema,
including executable fingerprint, capture provenance, and observed version.
Readers reject unsupported versions, unknown or duplicate JSON properties,
duplicate IDs, malformed records, invalid schemas, and oversized files.
Writers serialize through an adjacent lock file and commit a flushed staging
file in the same directory atomically. The registry is separate from the
legacy Registry, portable inventory manifest versions 1–3, catalogs, and
scoped grants. `check` hashes the executable and optionally compares an
already captured version; it does not launch the executable. A stale result
does not update or authorize the record. Updating requires a new schema file
and explicit review.

On supported Linux x64/arm64 hosts, all explicit schema, capture and correction
inputs must also be identity-checked regular files. Final symbolic links and
special files (including a FIFO without a writer) are rejected before reading.
On Windows, explicit schema, capture and correction inputs reject network/device
paths and final reparse points and use the existing same-file identity check
before reading. These guards do not establish complete ancestor containment or
equivalent macOS filesystem containment. The registry reader is separate.

## Compare versioned schemas

Compare two existing schema files before deciding whether to register an update:

```text
anything command-schema compare <old-absolute-schema-file> <new-absolute-schema-file>
```

The deterministic JSON report lists added, removed, and changed command paths,
including argument and option additions/removals, type and requiredness changes,
argument position changes (one-based), flag alias additions/removals, short-name
changes, declared subcommand changes, and command review-state changes. Field
and review deltas contain only names, structural values, and booleans; free-text
descriptions and review reasons are omitted. It also reports executable identity and
observed version drift as booleans, without exposing executable paths. Both
inputs use the validated schema reader. Comparison is passive: it does not run
the described executable or modify a schema or registry.

## Review capture coverage

```text
anything command-schema coverage <absolute-schema-file>
```

This read-only JSON report separates captured command count, root and version
capture presence, declared children without a capture, missing immediate parents,
and paths requiring manual review. Paths are sorted token arrays (the root is
an empty array). `declaredCoverageComplete` means every captured command's
explicitly declared children and immediate parents are present, including the
root. It does not prove that help was exhaustive, executable identity is still
current, manual review is finished, or any execution is authorized. The report
uses only the supplied validated schema, never runs a command or changes a file.
A missing child beyond the supported capture path depth remains a visible gap,
not a recommendation to bypass the capture bounds.

## Passive executable detection

After building the CLI, identify one explicit executable path without starting
it:

```text
anything command-schema detect --executable <absolute-executable-path>
```

The result includes the resolved physical path and SHA-256 fingerprint. PATH
lookup takes explicit, operator-approved directory entries; the tool does not
read the ambient PATH or start a discovered file:

```text
anything command-schema detect --name dotnet --approved-path-entry /usr/bin --approve-path-candidates
anything command-schema detect --name sample.exe --approved-path-entry C:\Tools --approve-path-candidates
```

Repeat `--approved-path-entry` for each directory. Entries must be absolute.
Lookup considers at most 128 entries, returns at most 32 candidates, and has a
10-second overall deadline. On Windows, lookup considers the exact name or its
`.exe` form. Detection only reads and fingerprints candidate files.

## Consent-gated help and version capture

Running help for an arbitrary executable is code execution. Live capture
requires the exact current SHA-256, an absolute executable path, and the
`--confirm-code-execution` token. Help capture accepts only a bounded sequence
of command-name tokens followed by `--help`, `-h`, or `-?`; version capture
always uses the fixed `--version` argument. Both write to an explicit new file
and refuse to overwrite it:

```text
anything command-schema capture-version <absolute-executable> <sha256> <new-absolute-capture-file> --confirm-code-execution
anything command-schema capture-help <absolute-executable> <sha256> <new-absolute-capture-file> --confirm-code-execution -- sln --help
anything command-schema capture-help <absolute-executable> <sha256> <new-absolute-capture-file> --confirm-code-execution -- sln add --help
```

The standard Git CLI reports `git rev-list -h` with exit code 129 after
printing usage. Capture accepts that result only for the pinned standard Git
host and only when the output starts with the requested prefix,
`usage: git <command-path>`. Other Git help failures and all non-Git nonzero
help captures remain errors.

Each command starts only the exact pinned path and argument vector supplied by
the operator. The process uses no shell, receives a cleared environment with
temporary HOME/XDG and working directories, and the active installed .NET
runtime root when present (not an inherited caller setting). It has an eight-second deadline and a
64 Ki-character limit for each output stream. The wait returns on the first
output fault or cancellation deadline even when a sibling pipe has not finished.
The runner attempts process-tree termination when cancelled or over limit while
the launched process is still running. The
runtime process-tree termination API is best effort and cannot guarantee cleanup
of descendants after their leader exits on every supported OS. This is process
cleanup, not an OS sandbox. Captures use stdout, falling back to stderr when
stdout is empty. The executable fingerprint is checked before and after
capture. These checks bound the helper; they do not sandbox a program. Use live
capture only for a trusted executable whose help behavior the operator
approves. Unknown user-defined CLIs should use offline captures.

Capturing nested help is always a separate operator action. A command listed
in help never causes another process to start automatically.

## Offline captures and manual correction

For an unknown CLI, create one capture JSON file for each reviewed help output.
Use the same absolute executable identity in every file. `commandPath` names
the captured command; its elements must equal the command tokens in `arguments`
before the final help switch. For example, the root help capture uses:

```json
{
  "captureVersion": 1,
  "kind": "help",
  "source": "offline-captured-help",
  "executable": {
    "executablePath": "/opt/sample/bin/sample",
    "sha256": "<64-hex-sha256>"
  },
  "capturedAtUtc": "2026-12-25T12:00:00Z",
  "arguments": ["--help"],
  "commandPath": [],
  "helpText": "Usage: sample [<input>]\n\nCommands:\n  report  Render a report\n",
  "versionText": null
}
```

A nested capture uses `"arguments": ["report", "--help"]` and
`"commandPath": ["report"]`. Version captures use `"kind": "version"`,
`"arguments": ["--version"]`, an empty command path, and the observed output
in `versionText`.

The parser recognizes common `Usage`, `Commands`/`Subcommands`, `Arguments`,
and `Options`/`Flags` sections. Duplicate or malformed syntax is rejected.
Unknown value types and unsupported sections remain marked for review. Supply
an explicit correction file when reviewed help text leaves a field ambiguous:

```json
[
  {
    "commandPath": ["report"],
    "kind": "flag",
    "name": "--format",
    "type": "enum",
    "rationale": "MODE selects one of the documented output formats."
  }
]
```

Supported field types are `string`, `path`, `integer`, `number`, `boolean`,
`enum`, `duration`, `date`, and `string-array`. A correction can update a field
present in help; it cannot add a command or an input field. The correction and
its rationale are kept in schema provenance.

Create the schema at a new absolute path. All capture files must refer to the
same executable identity:

```text
anything command-schema create <new-absolute-schema-file> <capture-file>... --corrections <absolute-corrections-file>
anything command-schema show <absolute-schema-file>
```

The schema uses strict, bounded JSON, records a format version, capture argv,
timestamps, capture source, and SHA-256 hashes of the captured help and normalized (trimmed) version output. It does
not store raw help text. A partial tree can be stored, with missing parent
captures marked for review.

## Stale identity and version checks

The check command hashes the current executable without launching it. Pass a
separately consented `--version` capture to compare the observed version too:

```text
anything command-schema check <absolute-schema-file> <absolute-executable> <version-capture-file>
```

The result reports `current`, `version-unchecked`, `version-changed`, or
`executable-identity-changed`. A missing or replaced executable is stale.
Version comparison uses captured output only; `check` never runs a version
command.

## Reproducible dotnet example

This captures the installed .NET CLI's solution help from a pinned executable.
Use a new disposable directory so every output path is explicit and unused.
The command captures `dotnet sln`, then `dotnet sln add` as separate operator
actions:

```text
anything command-schema detect --executable <absolute-dotnet-path>
anything command-schema capture-version <absolute-dotnet-path> <sha256-from-detect> <new-directory>/dotnet-version.json --confirm-code-execution
anything command-schema capture-help <absolute-dotnet-path> <sha256-from-detect> <new-directory>/dotnet-sln-help.json --confirm-code-execution -- sln --help
anything command-schema capture-help <absolute-dotnet-path> <sha256-from-detect> <new-directory>/dotnet-sln-add-help.json --confirm-code-execution -- sln add --help
anything command-schema create <new-directory>/dotnet-sln-schema.json <new-directory>/dotnet-version.json <new-directory>/dotnet-sln-help.json <new-directory>/dotnet-sln-add-help.json
anything command-schema check <new-directory>/dotnet-sln-schema.json <absolute-dotnet-path> <new-directory>/dotnet-version.json
anything command-schema registry register <new-directory>/reviewed-schemas.json dotnet-sln <new-directory>/dotnet-sln-schema.json --reviewed
anything command-schema registry check <new-directory>/reviewed-schemas.json dotnet-sln <absolute-dotnet-path> <new-directory>/dotnet-version.json
```

The active test executable repeats this flow with the installed `dotnet` host
and a disposable HOME/XDG environment. The test suite does not authenticate,
install software, modify PATH, or write a real Registry, catalog, grant, or
user profile. Registry tests use only disposable files under the test root.

## Validation

Run the focused suite and the repository validation commands:

```text
dotnet restore AnythingBridge.slnx --locked-mode
dotnet build AnythingBridge.slnx --no-restore --configuration Release
dotnet run --project tests/AnythingBridge.Tests --no-build --configuration Release -- --command-schema-tests-only
dotnet run --project tests/AnythingBridge.Tests --no-build --configuration Release
```

The focused cases cover passive explicit and approved PATH detection, consent
and pin denial, unsafe argv, malformed and ambiguous help, typed nested fields,
manual correction, schema persistence, executable and version drift, bounded
output, cancellation cleanup, and real non-GitHub `dotnet` help capture.

## Real GitHub CLI help probe

The opt-in integration probe uses a caller-supplied absolute executable path
and SHA-256, never the user registry, and invokes only the existing fixed
version and recognized built-in help paths through `GhCommandInspector`:

```text
dotnet run --project tests/AnythingBridge.Tests --configuration Release --no-build -- --real-gh-inspection-e2e <absolute-gh-path> <sha256>
```

On December 26, 2026, a verified local Debian/Linux gh 2.108.0 executable
(SHA-256 `2b97bfda7384af0f6015b4dbe90e5179e85d875e0f074d83b29a38c62ac11bba`)
returned exit 0, schema version 3, review-only true, grantsExecution false,
128 bounded entries, and the `repo view` entry. Truncation, ambiguous flag and
usage syntax, unrecognized types/sections, unstructured arguments, and omitted
child help were reported for manual review; aliases/extensions were not
expanded. This is actual single-version help inventory evidence, not complete
command coverage, live account access, or arbitrary command execution.
