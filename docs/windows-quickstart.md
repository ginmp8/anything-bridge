# Windows quickstart: one read-only GitHub repository

This walkthrough is for the source prototype, not an installer or a production
release. Use Windows, .NET 10, a trusted GitHub CLI installation on PATH, and
an already authenticated GitHub.com account in the standard local profile.
Check the active login with `gh auth status --hostname github.com`. Do not
paste tokens into files, issues, or chat.

## Build and verify

```powershell
dotnet restore AnythingBridge.slnx --locked-mode
dotnet build AnythingBridge.slnx --no-restore --configuration Release
dotnet run --project tests/AnythingBridge.Tests --no-build --configuration Release
```

## Verify local Git HEAD, staged changes, and recent commits over stdio

The server reads the commit object ID for `HEAD` and whether the index
contains staged changes relative to `HEAD` in one operator-approved normal
local repository. The index check ignores submodules and unstaged changes.
A separate history probe returns up to five first-parent commit IDs from HEAD.
No probe returns paths, file contents, diffs, commit messages, or authors. All three MCP tools take no arguments; the operator
fixes the repository at CLI launch. Linked worktrees, reparse paths, alternate
object stores, and local config includes are rejected. The server does not
provide per-client grants or interactive pairing and is not issue #12
acceptance.

Use an already-installed standard Git for Windows host and a synthetic local
repository with one harmless empty commit. Pin the fixed host, then start the
stdio server:

```powershell
$git = Join-Path $env:ProgramFiles 'Git\cmd\git.exe'
$gitSha256 = (Get-FileHash -LiteralPath $git -Algorithm SHA256).Hash
$cli = '.\src\AnythingBridge.Cli\bin\Release\net10.0\AnythingBridge.Cli.dll'
$repo = '<absolute path to your synthetic repository>'
dotnet $cli serve-git-head $gitSha256 $repo --confirm
```

A trusted local MCP client can call `git_head_commit` for the commit object
ID, `git_has_staged_changes` for the versioned `hasStagedChanges` boolean, or
`git_recent_first_parent_commits` for the versioned `commitObjectIds` list,
newest first. The client cannot choose the repository, revision, or limit.
An unstaged edit alone does not make the boolean true; staging the same edit
does. A failed Git lookup is a tool error, not a false result. Windows Actions
requires a standard Git for Windows and .NET host for this focused check.

## Register and authorize one GitHub CLI repository

Register the local executable, then call a public repository you authorize.
Replace `<account>` with your active GitHub login before running the example.

```powershell
$cli = '.\src\AnythingBridge.Cli\bin\Release\net10.0\AnythingBridge.Cli.dll'
$inventory = dotnet $cli register gh | ConvertFrom-Json
dotnet $cli repo-view $inventory.sha256 '<account>' ginmp8 anything-bridge --confirm
```

Registration is only inventory. The second command explicitly authorizes that
one read-only scope for the process lifetime. It does not switch accounts.
If the binary fingerprint changes after an update, inspect the new installation
and register it again deliberately.

## Connect a trusted local MCP client

For stdio, configure the client to launch `dotnet` with these arguments
separately (use an absolute DLL path):

```text
<absolute-dll-path> serve-stdio <sha256> <account> ginmp8 anything-bridge --confirm
```

For Streamable HTTP, provide a cryptographically random 32-byte token
(64 hexadecimal characters) from your local secret store to the server's
`ANYTHING_BRIDGE_HTTP_TOKEN` environment variable and the trusted local client.
Start the server with a free port:

```text
dotnet <absolute-dll-path> serve-http 8787 <sha256> <account> ginmp8 anything-bridge --confirm
```

Use `http://127.0.0.1:8787/mcp` and send the bearer token in the Authorization
header from the client. Do not use a browser client, proxy, or hostname alias.
A missing or invalid token receives 401; an invalid Host or browser Origin
receives 403. List tools and call `github_repository_metadata` with empty
arguments. The response is for the configured repository only; a request that
tries to supply another repository must fail.

If the client cannot connect, check for a port conflict and confirm it uses
the numeric address. If only the backend request fails, check the expected login,
binary fingerprint and access to the pinned repository. This example uses one token. The [operator-managed grants mode](../README.md#separate-local-http-client-grants) accepts independently expiring credentials for the same fixed repository.

### Verify managed client revocation

Keep the original Windows installation test separate from this protocol check.
Use two trusted local MCP clients with independently generated tokens, each
stored in that client's supported private credential mechanism. Do not put a
token on a command line, in a redirected plaintext file, in the shell history,
or in the client configuration that will be shared as evidence.

1. In managed mode (`ANYTHING_BRIDGE_HTTP_USE_GRANTS=managed`, no single-token
   variable), provision two distinct IDs through the CLI. Use a private local
   token source with redirected stdin, an explicit UTC expiry, and `--confirm`.
   A redirected input stream is not itself proof of credential confidentiality.
   Stop if the client or operator does not have a private credential channel.
2. Start the HTTP server with the same fixed repository and process args above.
   In each client, negotiate MCP, list tools, then verify that
   `github_repository_metadata({})` returns the pinned repository. A request
   with a repository override or no bearer token must not reach the backend.
3. Run `anything http-client revoke <client-a> --confirm`. Do not restart
   the server. Verify client A receives HTTP 401 on its next request, while
   client B still calls the same pinned operation successfully. Revoke the
   remaining test client after the check.
4. Record the commit, Windows edition and architecture, client name and version,
   executable drift check, observed status codes, and stop/removal outcome.
   Redact authorization headers and never attach tokens or credential exports.

This demonstrates operator-managed provisioning and revocation, not an
interactive pairing protocol. For clean Windows acceptance, repeat on a fresh
Windows x64 user environment, verify the packaged binary's checksum, and use
a real supported MCP client. A hosted package `--help` smoke is not that test.

## Stop and remove

Stop the server, remove the client entry and discard its token; use a new
token before starting another server. `unregister gh --confirm` clears the
active inventory without deleting the GitHub CLI or changing its login.
The recovery snapshot is intentionally retained. Do not restore it unless
you want to reinstate its inventory. For full inventory removal, inspect the
AnythingBridge directory under LocalApplicationData and remove its registry
and backup files after stopping all bridge processes.

## Evidence

Independent clients in the Windows development environment negotiated MCP,
listed the tool and retrieved metadata from the real public repository.
The HTTP smoke rejected invalid tokens and Host/Origin headers; the stdio
smoke rejected a request-time repository change. The automated suite covers
credential-free fixtures. This was not a clean-machine acceptance run.
