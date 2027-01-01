# Packaged Linux consumer lane

## Windows ZIP extraction boundary (#28/#24)

The hosted Windows package consumer runs `windows_package_fixtures.py` before opening the downloaded artifact, then uses `windows_package_archive.py` instead of `ZipFile.extractall`. This change is limited to trusted hosted package ZIP verification. It retains the producer's root-level executable and nested runtime layout and leaves checksum, evidence, embedded identity, inventory, and smoke-command checks in place.

The extractor applies the Linux package ceilings of 20,000 ZIP entries and 1 GiB of expanded file data. It validates the complete ZIP manifest before writing; accepts only regular files and directories; rejects duplicate and case-colliding paths, traversal, absolute/drive/UNC/backslash paths, Windows stream syntax, reserved device names, trailing-dot/space aliases, reparse points, links, and special entries. Names follow a host-independent conservative case-folded collision policy. Files are copied in bounded chunks with declared-size and aggregate actual-byte checks and exclusive creation, so extraction does not replace an existing path. ZIP CRC/decompression errors fail verification. The fixture demonstrates that legacy `extractall` writes all three inert members despite a configured two-member ceiling, while the bounded extractor rejects the same archive before writing; all fixture writes stay in its own temporary sandbox.

Run `python3 .github/scripts/windows_package_fixtures.py` from the repository root for local fixture coverage. It checks inert nested-package ZIPs and traversal, Windows aliases/reserved names, collisions, symlinks/special entries, member and expanded-byte bounds, and a central/local size overrun. This validates a self-contained ZIP format policy on the local host; it is not a claim of native Windows CI acceptance. The hosted Windows consumer remains the Windows execution and package acceptance check. The bounds cover ZIP entry count and expanded bytes, not the compressed artifact file size; unsigned checksum and evidence remain consistency checks rather than publisher authentication.

The producer embeds the exact 40-character Git commit as assembly metadata when publishing. `anything --version` returns a bounded JSON build identity with `product: anything-bridge`, `releaseStatus: unreleased`, and the embedded `buildCommit` (null for a normal unpinned local build). The producer and all independent downloaded package consumers execute this fixed offline command and reject wrong/missing/duplicate identity fields or a different commit. This identity is consistency evidence, not publisher authentication or a released semantic version.

The `packaged-linux-consumer` job downloads only `anything-bridge-Linux-X64-${github.sha}`, produced by the Ubuntu member of the existing build matrix. It waits for the matrix job to finish so the artifact exists, and uses `always()` so a macOS matrix failure does not prevent checking an uploaded Ubuntu artifact. A cancelled matrix still cancels the consumer.

Before extraction, the consumer checks the single-entry `SHA256SUMS`, then verifies version 2 package evidence against the archive bytes, this workflow's exact 40-character commit, and `linux-x64`. After extraction it recomputes the dependency inventory and CycloneDX SBOM from the selected runtime target in `AnythingBridge.Cli.deps.json`, checks their embedded metadata hashes, and checks those hashes against the external artifact evidence before `--help`. Missing SBOM evidence and version 1 evidence are refused. The accepted runtime configuration targets `net10.0`, has no framework-dependent `frameworks`, and contains nonempty `includedFrameworks` entries with `name` and `version` only.

`anything-bridge.sbom.cdx.json` is a deterministic CycloneDX 1.6 JSON subset. Its components are only the NuGet package libraries selected by the published `.deps.json` runtime target, ordered by package ID (case-insensitive, then literal) and version. It records each package's literal ID/version and NuGet purl, plus the application name and build commit, runtime identifier, and selected runtime target. It contains no package hashes, license claims, dependency graph, vulnerability results, or operating-system inventory. The package build metadata and external artifact evidence bind its exact bytes; these unsigned hashes provide consistency checks, not publisher authenticity.

`python3 .github/scripts/package_runtime_report.py <directory>` reads only the local `AnythingBridge.Cli.deps.json` and `AnythingBridge.Cli.runtimeconfig.json` in that explicit directory and prints the declared selected runtime target, selected runtime-pack names/versions, and included framework names/versions as JSON. It reports literal declarations separately; it does not cross-validate runtime-pack RID and framework versions. It is a passive metadata summary: the declarations are not signed proof, it is not a full SBOM, it does not establish which runtime is installed, and it is not a vulnerability or compliance verdict.

Every supported package includes an external `anything-bridge.package-file-inventory.json` sidecar produced from the complete final publish tree. Each ordinal-sorted record contains the relative path, byte length, and lowercase SHA-256 of the regular file. The producer and each independent Windows, Linux, and macOS consumer compare all extracted files, including runtime binaries and embedded evidence, before running executable smoke commands. Missing, extra, altered (including same-length) bytes, malformed digests, and old size-only inventories are rejected. Use the consumer from the exact build revision; older artifacts did not include hashes on Windows or an inventory on POSIX. These unsigned consistency checks do not authenticate the publisher, establish a trusted release, or detect a coordinated replacement of the artifact and all its evidence.

The tar.gz reader validates every header before writing any file. It permits ordinary regular-file modes `0644`, `0664`, `0744`, `0755`, `0764`, or `0775` and directory modes `0755` or `0775`, normalizing extracted modes to `0644`/`0755`. The existing producer’s single root `.` directory and single `./` prefix are canonicalized; no other dot component is accepted. It rejects absolute paths, backslashes, empty/dot/traversal components, duplicate paths, case-folding collisions, file/directory collisions, links, devices, FIFOs, and all other member types. Limits are 20,000 members, 1,073,741,824 total declared regular-file bytes, and 1,073,741,824 bytes in the fully expanded gzip/tar stream (including headers). Extraction uses a private `TemporaryDirectory`, creates files exclusively, copies regular-file data only, and cleans up on success or failure.

Only after all checks pass does the lane run the fixed `AnythingBridge.Cli --help` command from the extracted directory, with stdin closed, a 30-second timeout, a minimal environment, and a temporary `HOME`. This is an offline packaged CLI smoke check. It does not establish clean-install behavior, native Windows acceptance, or signing acceptance.

`package_evidence_fixtures.py` contains deterministic inert fixtures for exact selected packages, build/runtime binding, stable SBOM output, missing SBOM, altered SBOM despite updated unsigned embedded hash, wrong sidecar hash, and inventory mismatch. `linux_package_fixtures.py` contains deterministic inert tar and evidence fixtures. It covers valid bounded extraction; traversal and absolute paths; symbolic and hard links; FIFOs; duplicate and colliding paths; invalid permissions; corrupt gzip; checksum mismatch; wrong commit and RID; artifact evidence binding; and wrong embedded metadata. These fixtures do not execute fixture payloads.

## Local Linux x64 side-by-side staging

`python3 .github/scripts/stage-linux-package.py <artifact-directory> <40-character-build-sha> <absolute-new-target>` verifies and stages one existing reviewed Linux x64 workflow artifact without launching package content. The artifact directory must contain exactly the commit-named `anything-bridge-linux-x64-<sha>.tar.gz`, `SHA256SUMS`, `package-evidence.json`, and `anything-bridge.package-file-inventory.json`, all regular non-symlink files. The script first snapshots all four inputs into private storage from bounded non-following regular-file handles (archive at most 1 GiB and sidecars at most 4 MiB each). Later changes to the original artifact cannot change the validated snapshot. The script verifies the checksum, unsigned version 2 archive/build/RID evidence, bounded tar.gz extraction, embedded evidence and its external bindings, self-contained runtime configuration, and complete physical file digest inventory before publication.

The target must be a fresh direct child of an existing directory owned by the caller with mode `0700`. The private parent path may not contain symbolic links or aliases. The script creates a separate mode `0700` temporary directory in that parent and publishes it with Linux `renameat2(RENAME_NOREPLACE)`; if the libc or kernel interface is unavailable, it fails closed. Existing targets are never replaced. Use trusted local paths; the check does not defend against arbitrary changes by the same user to the private target parent or against coordinated replacement of unsigned evidence. A failed verification removes only the temporary directories created by that invocation and leaves no final target. This is Linux x64 local staging using the reviewed workflow checks; it does not run `--help`, authenticate the publisher, establish a signed/released package, or prove clean-machine behavior. Roll back side by side by selecting an earlier explicit stage path. No automatic deletion or configuration, credential, registry, PATH, or permission changes occur.

The staging fixtures use inert archive bytes and verify a successful stage, exact artifact membership, refusal to overwrite existing files/directories or a symlink target, preservation of pre-existing target content, rejection of non-private and symlink-aliased paths, and cleanup after checksum and unsafe-archive failures. The two-build fixture uses distinct synthetic commits and payloads to check each matching stage/recheck pair, reject wrong pairing and same-length tampering, and confirm the earlier stage and original inputs remain untouched. They do not execute fixture binaries. For focused local checks, run `python3 .github/scripts/linux_package_fixtures.py` and `python3 .github/scripts/package_evidence_fixtures.py`; neither command builds, restores, downloads, or installs a package.

## Passive Linux x64 stage recheck

`python3 .github/scripts/recheck-linux-package.py <artifact-directory> <40-character-build-sha> <absolute-stage-directory>` explicitly rechecks an existing local stage against the exact four original workflow artifact inputs. It first snapshots those inputs through the same bounded, nofollow regular-file handles used by staging, then validates checksum, unsigned evidence, commit/RID, embedded metadata and runtime configuration through a bounded private temporary extraction; the sidecar must match the actual archived files before it can be used for recheck. It compares every staged regular file through descriptor-relative nofollow opens, including the relative path, byte length, SHA-256, and extracted permission mode; directory membership and modes also match the private extraction. Missing, extra, changed, symbolic-link, special, unstable, unowned, non-private-root, noncanonical, and aliased stage paths fail closed. Count and byte limits match the Linux package bounds. The separate temporary extraction is removed; the command does not execute, install, grant, remove, or modify the stage or original artifacts, and it does not export file contents. This is a point-in-time consistency check; it makes no execution-time guarantee and does not authenticate unsigned evidence. The file inventory records files; exact directory membership, including empty directories, is checked against the validated private extraction.

After successful verification, both local stage and recheck commands preserve their existing first stdout line and print a second line: `Unsigned consistency verified for build <40-character-build-sha> on linux-x64; this does not authenticate the publisher or establish a release.` They print no success identity when verification fails. This line reports unsigned consistency only; it does not authenticate a publisher or establish a release.

### Two-build side-by-side procedure

Use Linux x64 and two separately reviewed existing artifact directories, each containing only the four original inputs for its own exact, distinct 40-character lowercase build commit. Keep the original inputs in those separate directories. Set the variables below to absolute, non-aliased local paths; replace both commit placeholders with the reviewed commits. The staging parent must already exist, be owned by the current user, have mode `0700`, and contain no symlink or path alias. Both target paths must be new direct children of that parent. These commands only stage and recheck package files; they never invoke package content.

```sh
set -eu

build_a='REPLACE_WITH_EARLIER_REVIEWED_40_CHARACTER_COMMIT'
build_b='REPLACE_WITH_LATER_REVIEWED_40_CHARACTER_COMMIT'
artifacts_a='/absolute/path/to/original-artifacts-for-build-a'
artifacts_b='/absolute/path/to/original-artifacts-for-build-b'
stage_parent='/absolute/path/to/private-stage-parent'
stage_a="$stage_parent/stage-$build_a"
stage_b="$stage_parent/stage-$build_b"

valid_build_sha() {
    [ "${#1}" -eq 40 ] || return 1
    case "$1" in *[!0123456789abcdef]*) return 1 ;; esac
}
valid_build_sha "$build_a" && valid_build_sha "$build_b" && [ "$build_a" != "$build_b" ] || {
    printf '%s\n' 'Use two distinct reviewed lowercase 40-character commit IDs.' >&2
    exit 1
}
test "$artifacts_a" != "$artifacts_b"
test "$(stat -c '%u' -- "$stage_parent")" = "$(id -u)"
test "$(stat -c '%a' -- "$stage_parent")" = 700
test "$stage_a" != "$stage_b"
for target in "$stage_a" "$stage_b"; do
    if [ -e "$target" ] || [ -L "$target" ]; then
        printf 'Refusing existing stage target: %s\n' "$target" >&2
        exit 1
    fi
done

python3 .github/scripts/stage-linux-package.py "$artifacts_a" "$build_a" "$stage_a"
python3 .github/scripts/stage-linux-package.py "$artifacts_b" "$build_b" "$stage_b"
python3 .github/scripts/recheck-linux-package.py "$artifacts_a" "$build_a" "$stage_a"
python3 .github/scripts/recheck-linux-package.py "$artifacts_b" "$build_b" "$stage_b"
```

With `set -e`, any staging or recheck error, including a checksum mismatch, stops this sequence. Do not select a failed stage or overwrite either target. Preserve the earlier verified stage and its original inputs.

For a deliberate rollback decision, run this separate check from the reviewed source checkout. Re-establish the earlier build commit, its original artifact directory, and its explicit existing stage path from your own records (not from the newer artifact). This also applies if the newer stage failed its recheck.

```sh
set -eu
build_a='REPLACE_WITH_EARLIER_REVIEWED_40_CHARACTER_COMMIT'
artifacts_a='/absolute/path/to/original-artifacts-for-build-a'
stage_a='/absolute/path/to/private-stage-parent/stage-EARLIER_BUILD_COMMIT'

python3 .github/scripts/recheck-linux-package.py "$artifacts_a" "$build_a" "$stage_a"
rollback_stage="$stage_a"
printf 'Selected earlier verified rollback path: %s\n' "$rollback_stage"
```

Only select the earlier path if its fresh recheck succeeds; otherwise stop without selection. The printed selection records the earlier verified path for deliberate later use. It does not switch a symlink or alter either stage. Keep both stages and all four original inputs in each artifact directory. There is no package invocation, install or registration, PATH or symlink switch, or credential, configuration, or service change. The unsigned checksum and evidence checks establish consistency only; they do not authenticate a publisher or establish a release, fresh-machine, Windows, macOS, or runtime acceptance.

# Packaged macOS consumer lane

The `packaged-macos-consumer` job downloads `anything-bridge-macOS-${runner.arch}-${github.sha}`, produced by the matching macOS member of the build matrix. It independently checks that the host reports Darwin, runner reports ARM64, and native machine reports `arm64`; the consumer also supports the matching X64/`x86_64` pair and rejects unsupported or mismatched architectures. It binds the archive filename, checksum, external and embedded evidence, commit, and runtime identifier (`osx-arm64` or `osx-x64`) before running the fixed `AnythingBridge.Cli --help` command. The consumer uses the same bounded POSIX tar.gz extractor and self-contained runtime configuration rules as Linux. `macos_package_fixtures.py` covers both valid architecture mappings, mismatched/unsupported mappings, foreign hosts, both exact embedded and artifact RID bindings, and incorrect runtime targets using inert data. This lane has not established native macOS verification until its hosted job passes.

# Optional independent Linux MCP package acceptance (#10/#22/#28)

`python3 .github/scripts/accept-linux-dotnet-mcp.py <artifact-directory> <40-character-build-sha>` is an opt-in Python standard-library MCP JSONL client for one existing Linux x64 workflow artifact directory. The directory must contain exactly the commit-named archive, `SHA256SUMS`, `package-evidence.json`, and `anything-bridge.package-file-inventory.json`, all regular non-symlink files. The expected SHA may instead be supplied as `BUILD_SHA`. The consumer snapshots the four bounded artifact inputs into private storage using the existing Linux stager; checksum, artifact binding, extraction, embedded evidence, runtime configuration, and file inventory are checked before apphost execution. The first bounded apphost invocation verifies its embedded build identity. These unsigned checks establish consistency, not authenticity; select only a trusted build or workflow artifact. It then negotiates the supported MCP protocol version, requires the advertised tools capability and the exact production tool schema, and exchanges each request and response in lifecycle order. Tool-denial results and JSON-RPC errors are validated separately. It compares the successful structured inventory with an independently executed `/usr/share/dotnet/dotnet --list-sdks`. Stdout, stderr, frame size, process lifetime, and extraction are bounded; inert child fixtures exercise sequencing, malformed/duplicate responses, tool-error semantics, truncation, output limits, and timeout cleanup. It creates no grant, performs no auth test, uses no caller credentials or network, and removes only its private temporary extraction.

On Debian/Linux x64, after the existing package artifact is already available locally, run the independent consumer against its exact artifact directory and explicit build SHA:

```sh
python3 .github/scripts/accept-linux-dotnet-mcp.py "artifacts" "<40-character-build-sha>"
```

This acceptance command does not build, restore, download, install, or modify a global runtime. Do not use it to run an arbitrary archive: the expected SHA must identify the exact existing workflow artifact directory. A successful run establishes only a local Debian isolated archive consumer on the recorded revision. Local acceptance of the product archive built from `2e8c90e254aa1407b58c732807e7bc41b17670db` (SHA-256 `ed57750898063d18b4ed14908918308345486e7d8c15d07f99370ea4fe758afe`) passed the existing consumer and this independent client on Debian on 2026-12-27. The acceptance client itself is not bundled in that archive. It does not establish a clean physical machine, Windows, hosted CI, native Codex/API compatibility, or broader #10/#22/#28 completion.

# Optional independent Linux Streamable HTTP package acceptance (#11/#18)

`python3 .github/scripts/accept-linux-dotnet-http.py <artifact-directory> <40-character-build-sha>` is an opt-in Python standard-library HTTP client for one already existing, trusted Linux x64 workflow artifact directory. It reuses the package stager, exact apphost build identity check, and fixed standard-host inventory comparison. After staging, it creates a private temporary catalog and scoped grants, registers and enables only `dotnet_sdk_inventory` against the exact SHA-256 of `/usr/share/dotnet/dotnet`, and starts one packaged `serve-http-scoped` child on literal loopback. Before sending any request, it confirms through Linux `/proc` socket ownership that the selected listener belongs to that child; readiness timeout or a different owner fails closed. No package is built, downloaded, or installed.

The acceptance exercises the 2025-11-25 lifecycle through two independent exact-scope clients (`initialize`, `notifications/initialized`, `tools/list`, and one fixed no-argument `tools/call` each), plus a missing-token HTTP 401, a third authenticated client with no scope whose list is empty and call is denied, and a fourth exact-scope client whose sole call checks the production invalid-arguments tool denial. Tokens are random, ephemeral, held only in memory, and only their digests enter the private temporary grant file. Calls are sent once with no automatic retry. The client accepts bounded JSON or SSE response bodies according to the actual response `Content-Type`, rejects redirects, unexpected session headers and non-loopback destinations, disables proxy use through a literal socket connection, and applies an absolute monotonic deadline to each exchange and every read. Notification HTTP 202 must have an empty explicitly framed body. Linux `/proc` listener ownership is rechecked before each connection and before each authenticated request. The output inventory must equal an independently invoked standard `dotnet --list-sdks` result. It cleans up the owned child and its private temporary tree.

Run only against the exact artifact directory and SHA you selected as trusted:

```sh
python3 .github/scripts/accept-linux-dotnet-http.py "artifacts" "<40-character-build-sha>"
```

The inert decoder, fake slow-drip reader, streaming SSE reader, notification-body, listener-owner, session-header, and protocol-control fixtures can be run without package execution or real sockets. They distinguish a tool-denial envelope from a synthetic JSON-RPC error. The unknown-tool error example is a parser fixture, not an observed HTTP product result:

```sh
python3 .github/scripts/accept-linux-dotnet-http.py --fixtures-only
```

Local execution on Debian x64, 2026-12-27: push workflow [52110303939](https://github.com/ginmp8/anything-bridge/actions/runs/52110303939), exact build `b908c38dd2ecb01d16a9b31b9903238a8ce23448`, artifact [17976179536](https://github.com/ginmp8/anything-bridge/actions/runs/52110303939/artifacts/17976179536). The downloaded wrapper SHA-256 `e57c33bbce6fede0edd671b39fa589a35c50933b71f53d6649d326f304718f3b` matched the Actions digest; the inner Linux archive SHA-256 was `2b2a21c772efdf8742bfe4b5edbe38a328f61ccdc0d78b2aab42879348f81828`. The original consumer verified checksum, embedded evidence, exact build identity, file inventory and startup. The independent HTTP consumer initially failed on an initialized-notification response (the exact status was not logged; cause unconfirmed); after adding status diagnostics, two separate fresh isolated acceptance runs completed successfully at 10:11:02 and 10:12:34 BRT. No uncertain call was replayed within a session. This is not proof that the intermittent failure cause was eliminated. No real account or external connection was used by the acceptance client.

This establishes only local Linux x64 package HTTP acceptance on the recorded revision. It makes no native Windows, clean physical install, hosted CI, publisher authentication, or broad #11/#18 completion claim. The HTTP process deliberately uses the existing read-only inventory integration and its exact temporary scope; it adds no product authority or product code.

# Portable skill archive

`tests/skills/package.py <skill-name> <new-output.zip>` exports one skill to a caller-selected path and opens it exclusively, so an existing destination is never overwritten. The deterministic ZIP contains that skill directory as its sole root, including `SKILL.md`, `agents/openai.yaml`, and its local `references/contract.md`. No installation or registration occurs.

The build workflow runs `tests/skills/validate.py` and exports all six skills and uploads one separate `portable-skill-${github.sha}` artifact. The source validator checks source-to-archive exact bytes and standalone links. Its consumer downloads the artifact into a clean runner workspace and independently checks each exact expected skill identity, bounded regular archive members, and local references. It also compares the exact archive bytes against the reviewed source checkout. These checks do not establish native agent-host activation, host-specific skill discovery, or runtime acceptance; those require testing in the target agent host.


## Debian 13 native prerequisites and clean-host witness

A self-contained Linux x64 archive includes the managed runtime but still needs native libraries from the target OS. For .NET 10 on Debian 13, [Microsoft's distribution-specific dependency list](https://learn.microsoft.com/en-us/dotnet/core/install/linux-debian#dependencies) identifies certificates, libc, GCC and C++ runtime libraries, Kerberos GSSAPI, ICU, OpenSSL, and time-zone data. The Debian 13 package names are `ca-certificates`, `libc6`, `libgcc-s1`, `libgssapi-krb5-2`, `libicu76`, `libssl3t64`, `libstdc++6`, and `tzdata`. Check them for the actual target release; use its trusted package manager. Do not install a full .NET SDK/runtime merely to run the self-contained archive, disable globalization to hide a missing dependency, or remove shared OS libraries during application cleanup.

The independently provisioned Debian 13.8 witness recorded in [the acceptance matrix](../docs/acceptance-matrix.md#independently-provisioned-debian-138-linux-x64-2026-12-28) observed a real startup abort on the unmodified minimal image without ICU. On a second clean guest with only the missing native package added, the same artifact passed verified user-local staging, offline CLI and inert TRX checks, exact build identity, overwrite refusal, post-use recheck, and removal with no separately installed .NET SDK/runtime or unrelated package-manifest change. This does not extend acceptance to other operating systems or interactive client pairing.
