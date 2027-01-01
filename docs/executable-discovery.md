# Executable discovery

Executable discovery records a local file path and SHA-256 inventory fingerprint. It does not run a candidate or establish who published it.

## Bounds and inputs

`GhDiscovery` accepts fully qualified paths, checks at most 128 PATH entries, limits paths to 32,768 characters and 256 components, resolves at most 32 link or junction hops, hashes at most 128 MiB, and uses a cooperative 10-second deadline. A missing, oversized, inaccessible, unsupported, or deadline-expired candidate is unavailable. Caller cancellation remains an `OperationCanceledException` carrying the caller token. Synchronous operating-system metadata calls are not hard real-time and may outlive a cooperative deadline.

`CommandExecutableDiscovery` uses the same file inspection for explicit paths. PATH lookup takes only supplied absolute directories and requires the explicit approval flag; it examines at most 128 entries and returns at most 32 candidates. It never starts a discovered executable.

## Final file check

On platforms with a native identity helper, discovery captures file identity before opening the content and rejects a changed object at the final open. It hashes from the opened handle, checks the handle size, and verifies that the path still names the same physical file before returning an inventory result.

- On Linux x64 and arm64, `statx` must report a regular file and its device, inode, size, and mode. The final open uses nonblocking and no-follow flags; a second `statx` on the descriptor must match the path snapshot. Missing `statx`, an unsupported architecture, a special file, a link introduced at the final component, or an identity change fails closed.
- On Windows, a no-follow `CreateFile` handle must be a disk file without directory, device, or reparse-point attributes. The opened handle's volume serial, file index, size, and attributes must match the pre-open snapshot. UNC/device namespace paths and mapped network drives are rejected.
- On macOS x64 and arm64, a direct LP64 `stat` layout is used with the matching libc `lstat` and `fstat` inode64 symbols. The path snapshot and opened descriptor must match on device, inode, length, mode, modification time, and status-change time. The final open uses `O_NONBLOCK`, `O_NOFOLLOW`, and `O_CLOEXEC`; the path is checked again after hashing. Atime is deliberately excluded because reading may update it. Missing native symbols, unsupported macOS architectures, special files, a final-component link, or identity drift fail closed. This uses Apple's published `stat` field definitions and symbol aliases; it does not depend on the .NET Unix PAL layout.
- Other Unix targets without a native identity helper retain the prior managed path: discovery checks `FileInfo` length and executable bits, hashes through a `FileStream`, then rechecks length and resolved path. A same-size replacement or special-file race during final open is not reliably detected there, and a raced FIFO can block inside the synchronous open after the cooperative deadline returns. Ordinary executable files remain discoverable on those targets.
- Unsupported Linux architectures and Linux hosts without the required `statx` support return unavailable.

The Linux file helper is shared with Git metadata reads, which also use a nonblocking no-follow open and validate the opened handle. Apple's [LP64 `stat` definition](https://github.com/apple-oss-distributions/xnu/blob/main/bsd/sys/stat.h), [inode64 symbol aliases](https://github.com/apple-oss-distributions/xnu/blob/main/bsd/sys/cdefs.h), [Darwin fixed-width type definitions](https://github.com/apple-oss-distributions/xnu/blob/main/bsd/sys/_types.h), and [open flags](https://github.com/apple-oss-distributions/xnu/blob/main/bsd/sys/fcntl.h) define the macOS ABI used here. Apple's [open manual](https://github.com/apple/darwin-xnu/blob/main/bsd/man/man2/open.2) documents nonblocking open behavior used by the bounded FIFO regression check. [Apple's secure file guidance](https://developer.apple.com/library/archive/documentation/Security/Conceptual/SecureCodingGuide/Articles/RaceConditions.html) describes descriptor-based `open`/`fstat` checks.

## Identity and execution authority

SHA-256 identifies bytes for inventory and drift checks. It is not a publisher signature, publisher identity, proof of ownership, permission, or execution grant. Command-schema inventory remains `inventory-only`; explicit PATH approval only permits candidate listing. Live help or version capture separately requires an exact current fingerprint and the `--confirm-code-execution` consent token.

The repository metadata backend rechecks the executable fingerprint and authorization immediately before its process-start handoff. The operating system still starts by pathname after the inspection handle closes, so a local process can replace the file or a parent path in the remaining check-to-launch window. These checks narrow that window; they do not make process launch atomic or sandbox the executable.

## Verification

Safety tests use owned inert files and exercise same-size replacement and final-link replacement on Linux x64/arm64, Windows, and supported macOS x64/arm64. The FIFO replacement case is bounded on Linux and macOS: Linux uses its existing nonblocking peer-release path; macOS uses a nonblocking FIFO writer only if inspection has not returned, so a regression cannot leave the check waiting indefinitely. Existing tests cover size limits, cancellation, PATH bounds, link resolution, and inventory-only command-schema behavior. Windows-specific branches require a Windows runner, and macOS architecture-specific branches require a macOS runner, for execution evidence.
