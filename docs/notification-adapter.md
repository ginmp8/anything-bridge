# Reviewed desktop notification adapter

Issue #16 adds one Linux adapter for the installed Debian `xfce4-notifyd`
0.9.7-2 application. It uses the standard `/usr/bin/gdbus` executable to read
the server information and capabilities defined by the
[Desktop Notifications 1.2 D-Bus protocol](https://specifications.freedesktop.org/notification/1.2/protocol.html).
The reviewed service is `org.freedesktop.Notifications`, the object path is
`/org/freedesktop/Notifications`, and the interface is
`org.freedesktop.Notifications`.

## Commands

```text
anything notification manifest pin <absolute-manifest-file> --confirm
anything notification manifest revoke <absolute-manifest-file> --confirm
anything notification get-server-information <absolute-manifest-file> --confirm
anything notification get-capabilities <absolute-manifest-file> --confirm
```

## Portable Skill

Generate a deterministic UTF-8 `SKILL.md` on stdout, or compare a saved file
byte-for-byte with the current generated contract:

```text
anything generate skill notification <absolute-reviewed-manifest-file>
anything generate skill check-notification <absolute-reviewed-manifest-file> <absolute-skill-file>
```

Both commands require a valid active version 1 manifest and a current
`/usr/bin/gdbus` fingerprint matching the reviewed pin. They only read local
files and hash the fixed executable; they do not access D-Bus, launch commands,
or modify the manifest. The generated Skill declares only the two adapter reads,
requires explicit operator consent before either invocation, and contains no
manifest path or backend digest. The check uses bounded regular-file reads and
rejects missing, linked, oversized, malformed, revoked, stale, or edited input.

`manifest pin` reads and hashes only `/usr/bin/gdbus`, creates a new version 1
manifest with owner-only permissions, and prints the same JSON to stdout. The
parent directory must already exist, and an existing target is never replaced.
The manifest records the reviewed application and protocol versions, exact
service, path, interface and method allowlist, backend path and SHA-256, local
bus policy, specification URL, and live-fixture provenance. It has no capture
timestamp, so the JSON is repeatable for the same installed `gdbus` bytes.

The hash is an operator pin for later change detection. It does not establish
publisher identity or package authenticity. `GetServerInformation` is also
self-reported by the D-Bus service and does not authenticate its publisher.
`manifest revoke` changes the manifest status to `revoked`; subsequent calls
reject it. Pin a new manifest after an intentional backend update. Calls
re-read the manifest and recheck the executable fingerprint before and after
each child process.

Successful commands print typed JSON. `get-server-information` returns
`name`, `vendor`, `version`, and `specificationVersion`. `get-capabilities`
returns a `capabilities` string array. It checks the server information first,
then returns the capability list. Capability names must be unique, recognized
by the 1.2 specification, or match the observed Xfce extension
`x-canonical-private-icon-only`. Other unknown extensions fail closed. The
result cannot include both `icon-multi` and `icon-static`.

Exit code `0` means success, `1` means the manifest, local bus, executable, or
backend operation failed validation or execution, and `2` means unsupported
platform or invalid CLI arguments. Error output uses stable `notification_*`
codes. Child stderr and process details are discarded.

## Execution boundary

The adapter runs on Linux only and fails closed elsewhere. It accepts exactly
two application methods, with no method arguments: `GetServerInformation` and
`GetCapabilities`. Before either application call it asks the session bus for
the existing owner of `org.freedesktop.Notifications`, then addresses that
owner by its bus-assigned unique name. This fixed, read-only bus-owner check
prevents a call from starting an unowned notification service through D-Bus
autoactivation. A missing owner fails without contacting the application.

The session address comes from `DBUS_SESSION_BUS_ADDRESS`, or from
`$XDG_RUNTIME_DIR/bus` when the address is unset. It must be a literal
`unix:path=...` address for `/run/user/<numeric-id>/bus` or a
`/tmp/dbus-<token>` path created by `dbus-run-session`, optionally followed by
a valid D-Bus GUID. TCP, the system bus socket, other local paths, abstract
sockets, encoded paths, path traversal, and extra address attributes are
rejected. The child receives only that validated address and `LC_ALL=C`; it
gets no caller arguments, shell, inherited credentials, or other parent
environment variables. All gdbus arguments are assembled from fixed constants
and the validated bus owner. There are no notification send, close, history,
or arbitrary method operations.

The child process has a two-second D-Bus call timeout and an eight-second
overall operation deadline. Stdout is capped at 16 Ki characters and stderr
at 4 Ki characters; either cap or the deadline kills the process tree. Output
parsing rejects unknown result shapes, extra text, duplicate capabilities,
unsupported server identity, and invalid capability names.

The backend is re-fingerprinted around each process invocation, but the
filesystem check and OS process start are not atomic. A same-user process can
still replace the path in that interval. The bus owner and manifest status
checks also cannot stop a call already in flight when the daemon exits or the
manifest is revoked.

## Real daemon fixture

The test suite runs a real integration when Linux has `/usr/bin/gdbus`,
`dbus-run-session`, `xvfb-run`, the D-Bus activation service, and Debian
`xfce4-notifyd` 0.9.7-2. It starts `xvfb-run -a dbus-run-session` with temporary
`HOME`, `XDG_CONFIG_HOME`, `XDG_CACHE_HOME`, and `XDG_DATA_HOME` directories,
activates the real daemon only on that private bus, and checks actual server
information and capabilities. No notification is sent. `dbus-run-session`
and `xvfb-run` stop their private services when the child exits; the test
runner kills the process tree if its 60-second deadline expires. When a
prerequisite is absent, the suite
prints a `SKIP notification live fixture: missing ...` line naming that exact
prerequisite.

Run it with the locked dependencies already restored:

```sh
dotnet run --project tests/AnythingBridge.Tests --configuration Release -- --notification-adapter-tests-only
dotnet run --project tests/AnythingBridge.Tests --no-build --configuration Release
```
