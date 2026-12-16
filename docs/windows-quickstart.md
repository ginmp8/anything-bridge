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
