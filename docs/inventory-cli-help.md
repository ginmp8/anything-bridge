# Offline inventory CLI help

The inventory help is available without supplying a capture:

```sh
anything inventory --help
anything inventory git-status --help
anything inventory dotnet-packages --help
```

The scoped form works for `openapi`, `dotnet-sdks`, `dotnet-runtimes`,
`dotnet-packages`, `git-status`, `git-log`, and
`github-metadata-descriptor`. Help exits successfully and does not read stdin,
invoke a tool, inspect capture files, write state, access the network, or grant
execution. Unknown kinds and extra arguments return exit code 2.

## Capture inputs

Text modes read the explicitly supplied text capture from stdin. Git modes read
raw stdin bytes so NUL framing and UTF-8 validation are preserved. The bridge
does not run the command shown in a capture recipe; run it separately and pipe
or redirect its output:

| Kind | Accepted input | Limits |
| --- | --- | --- |
| `openapi` | UTF-8 JSON OpenAPI 3.0.x or 3.1.x document | 1 MiB; 256 operations; 64 projected parameters per scope |
| `dotnet-sdks` | Text lines from `dotnet --list-sdks`, shaped as `<version> [<absolute-base-path>]` | 16,384 characters; 64 entries |
| `dotnet-runtimes` | Text lines from `dotnet --list-runtimes`, shaped as `<framework> <version> [<absolute-runtime-path>]` | 16,384 characters; 64 entries |
| `dotnet-packages` | JSON from `dotnet package list --include-transitive --format json --output-version 1`; only the unfiltered report with `version: 1` and `parameters: "--include-transitive"` is accepted | 1 MiB; 128 projects; 64 frameworks per project; 10,000 packages |
| `git-status` | Raw `git status --porcelain=v1 -z` bytes | 1 MiB; 4,096 records; 16 KiB per UTF-8 path |
| `git-log` | Raw bytes from `git log --no-color --no-decorate --encoding=UTF-8 -z --format='tformat:%H%x00%P%x00%ct%x00%s'` | 1 MiB; 4,096 records; 2 parents; 16 KiB per UTF-8 subject |
| `github-metadata-descriptor` | No input | Fixed descriptor output |

Example text and binary captures:

```sh
dotnet --list-sdks | anything inventory dotnet-sdks
dotnet package list --include-transitive --format json --output-version 1 | anything inventory dotnet-packages
git -C "$repo" status --porcelain=v1 -z --ignored=traditional | anything inventory git-status
git log --no-color --no-decorate --encoding=UTF-8 -z --format='tformat:%H%x00%P%x00%ct%x00%s' > git-log.bin
anything inventory git-log < git-log.bin
anything inventory github-metadata-descriptor
```

Git status and log require redirected stdin. Their parsers reject malformed or
truncated framing, invalid UTF-8, and over-limit data. The .NET parsers accept
only the documented capture shapes and bounds above. All modes describe
supplied evidence only; inventory output does not establish completeness or
authorize later command execution.
