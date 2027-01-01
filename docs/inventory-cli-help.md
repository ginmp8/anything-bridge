# Offline inventory CLI help

The inventory help is available without supplying a capture:

```sh
anything inventory --help
anything inventory git-status --help
anything inventory git-numstat --help
anything inventory dotnet-packages --help
```

The scoped form works for `openapi`, `dotnet-sdks`, `dotnet-runtimes`,
`dotnet-packages`, `dotnet-trx`, `git-status`, `git-log`, `git-numstat`, and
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
| `dotnet-trx` | Supplied TeamTest 2010 XML with one direct `ResultSummary` and one direct `Counters` declaring total, executed, passed and failed | 1 MiB measured as UTF-8 after decoding, 64 XML levels |
| `git-status` | Raw `git status --porcelain=v1 -z` bytes | 1 MiB; 4,096 records; 16 KiB per UTF-8 path |
| `git-log` | Raw bytes from `git log --no-color --no-decorate --encoding=UTF-8 -z --format='tformat:%H%x00%P%x00%ct%x00%s'` | 1 MiB; 4,096 records; 2 parents; 16 KiB per UTF-8 subject |
| `git-numstat` | Raw bytes from `git diff --numstat -z` | 1 MiB; up to 4,096 records; up to 16 KiB per UTF-8 path |
| `github-metadata-descriptor` | No input | Fixed descriptor output |

Example text and binary captures:

```sh
dotnet --list-sdks | anything inventory dotnet-sdks
dotnet package list --include-transitive --format json --output-version 1 | anything inventory dotnet-packages
anything inventory dotnet-trx < reviewed-results.trx
git -C "$repo" status --porcelain=v1 -z --ignored=traditional | anything inventory git-status
git log --no-color --no-decorate --encoding=UTF-8 -z --format='tformat:%H%x00%P%x00%ct%x00%s' > git-log.bin
anything inventory git-log < git-log.bin
git diff --numstat -z > git-numstat.bin
anything inventory git-numstat < git-numstat.bin
anything inventory github-metadata-descriptor
```

Git status, log, and numstat require redirected stdin. Their parsers reject malformed or
truncated framing, invalid UTF-8, and over-limit data. Numstat preserves record order.
Its summary includes a checked total entry count and checked line totals for text
records; binary records have null line counts and are counted explicitly. Paired paths
preserve old and new names but do not identify whether Git classified the change as a
rename or copy. Path uniqueness applies to destinations: an old source path may recur
for multiple copy destinations or also appear as another record's destination. A paired
record with identical old and new paths is rejected. Summary line totals cover text
records only. The .NET parsers accept
only the documented capture shapes and bounds above. All modes describe
supplied evidence only; inventory output does not establish completeness or
authorize later command execution.
