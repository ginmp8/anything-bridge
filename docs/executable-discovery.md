# Executable discovery

Executable discovery records a local file path and SHA-256 inventory fingerprint. It does not run a candidate or establish who published it.

## Bounds and inputs

`GhDiscovery` accepts fully qualified paths, checks at most 128 PATH entries, limits paths to 32,768 characters and 256 components, resolves at most 32 link or junction hops, hashes at most 128 MiB, and uses a cooperative 10-second deadline. A missing, oversized, inaccessible, unsupported, or deadline-expired candidate is unavailable. Caller cancellation remains an `OperationCanceledException` carrying the caller token. Synchronous operating-system metadata calls are not hard real-time and may outlive a cooperative deadline.

`CommandExecutableDiscovery` uses the same file inspection for explicit paths. PATH lookup takes only supplied absolute directories and requires the explicit approval flag; it examines at most 128 entries and returns at most 32 candidates. It never starts a discovered executable.

## Final file check

On Linux and Windows, discovery captures file identity before opening the content and rejects a changed object at the final open. It hashes from the opened handle, checks the handle size, and verifies that the path still names the same physical file before returning an inventory result.

- On Linux x64 and arm64, `statx` must report a regular file and its device, inode, size, and mode. The final open uses nonblocking and no-follow flags; a second `statx` on the descriptor must match the path snapshot. Missing `statx`, an unsupported architecture, a special file, a link introduced at the final component, or an identity change fails closed.
- On Windows, a no-follow `CreateFile` handle must be a disk file without directory, device, or reparse-point attributes. The opened handle's volume serial, file index, size, and attributes must match the pre-open snapshot. UNC/device namespace paths and mapped network drives are rejected.
- On macOS and other Unix targets without the Linux identity helper, discovery preserves the prior supported managed path: it checks `FileInfo` length and the Unix executable bits, hashes through a `FileStream`, then rechecks length and resolved path. The current .NET public API does not expose a no-follow, nonblocking open together with a stable identity from that same handle. These targets therefore have weaker identity verification: a same-size replacement or special-file race during final open is not reliably detected, and a raced FIFO can block inside the synchronous open even after the caller’s cooperative deadline returns. Discovery remains available for ordinary executable files.
- Unsupported Linux architectures and Linux hosts without the required `statx` support return unavailable.

The Linux file helper is shared with Git metadata reads, which also use a nonblocking no-follow open and validate the opened handle. [Apple's secure file guidance](https://developer.apple.com/library/archive/documentation/Security/Conceptual/SecureCodingGuide/Articles/RaceConditions.html) documents the descriptor-based `open`/`fstat` sequence. This implementation does not define a Darwin `stat` structure by hand because [.NET's Unix runtime maintainers note that these structures vary across targets](https://github.com/dotnet/runtime/issues/15176).

## Identity and execution authority

SHA-256 identifies bytes for inventory and drift checks. It is not a publisher signature, publisher identity, proof of ownership, permission, or execution grant. Command-schema inventory remains `inventory-only`; explicit PATH approval only permits candidate listing. Live help or version capture separately requires an exact current fingerprint and the `--confirm-code-execution` consent token.

The repository metadata backend rechecks the executable fingerprint and authorization immediately before its process-start handoff. The operating system still starts by pathname after the inspection handle closes, so a local process can replace the file or a parent path in the remaining check-to-launch window. These checks narrow that window; they do not make process launch atomic or sandbox the executable.

## Verification

Safety tests use owned inert files and exercise same-size replacement, final-link replacement, and a Linux FIFO introduced after metadata validation on platforms with the corresponding identity/open guarantees. The FIFO case verifies that inspection returns without waiting for a peer. Existing positive discovery and command-schema tests run on macOS using its managed path. Existing tests cover size limits, cancellation, PATH bounds, link resolution, and inventory-only command-schema behavior. Windows-specific branches are covered by the same test source but require a Windows runner for execution evidence.
