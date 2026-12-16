# Threat model and current limitations

The caller controls its environment and `PATH`; catalog contents and executable
files can be modified by local processes. Passive discovery reads bounded
executable bytes and writes a local catalog. The library also contains one
explicitly granted, read-only GitHub repository metadata operation. The current
CLI does not expose grant management, that operation, or a network listener.
Catalog entries are never interpreted as permissions.

The catalog is not tamper-proof. Normal user filesystem permissions are
required; its lock coordinates only cooperating writers. Discovery bounds PATH
length, entry count, executable size, and supports cancellation, but local
filesystem behavior and races remain outside those limits. File symlinks are
resolved before fingerprinting. Hashes neither authenticate a publisher nor
prevent replacement between the final fingerprint check and process start.

The metadata operation accepts only a validated client ID and exact owner and
repository names. Its in-memory policy starts empty, binds a grant to that
client, repository, and `gh` fingerprint, and checks revocation atomically at
process start. Restart loses all grants. It launches the resolved executable
without a shell and with fixed `gh repo view` arguments, disables prompts and
pagers, caps each output stream, applies a timeout, and kills the process tree
on cancellation or output overflow. Raw stderr is discarded. The subprocess
inherits the caller's environment so `gh` can use local authentication; editor
and pager variables are removed, but this is not an OS sandbox and does not
confine the executable's file access. Revocation does not stop an operation
whose process has already started.

The real `gh` backend has not been exercised against GitHub in this batch. The
policy is an in-process API, not a durable pairing or consent flow. Do not rely
on agent instructions or catalog data to enforce these controls, and do not
describe this prototype as a production security boundary.
