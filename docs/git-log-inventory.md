# Offline Git commit log inventory

`anything inventory git-log` parses only explicitly supplied raw standard input. It never runs Git or opens a repository. Capture bytes with this exact Git command, then pipe the capture to Anything Bridge:

```sh
git log --no-color --no-decorate --encoding=UTF-8 -z --format='tformat:%H%x00%P%x00%ct%x00%s' > git-log.bin
anything inventory git-log < git-log.bin
```

The format uses Git's full commit object name (`%H`), space-separated parent object names (`%P`), committer date as Unix timestamp (`%ct`), and subject (`%s`). `-z` terminates each `tformat:` record with NUL; the `%x00` directives delimit the four fields. The parser preserves Git's source order. See the official [pretty formats](https://git-scm.com/docs/pretty-formats) and [git log](https://git-scm.com/docs/git-log) documentation.

The version 1 JSON inventory allows at most 1 MiB of input, 4,096 records, two parents per record, and 16 KiB of UTF-8 subject per record. It accepts lowercase 40-character SHA-1 or 64-character SHA-256 object names and requires one consistent length throughout a capture. Empty input is a valid empty inventory. Empty subjects are valid. A timestamp is the signed integer number of seconds since the Unix epoch from the commit object's committer date; it is not the author date, a push time, or a time-zone formatted local date. Timestamp input must be the canonical signed `Int64` decimal spelling emitted in JSON: no leading plus, leading zero, or negative zero.

The two-parent limit deliberately excludes octopus merges. If the supplied capture contains any commit with more than two parents, the entire capture is rejected and no JSON inventory is emitted. Choose this scope deliberately when capturing history; this limit must not be taken as evidence that a capture is complete.

Truncated fields, invalid UTF-8, malformed timestamps, duplicate full object identities, mixed object-name lengths, excess parents, and over-limit input fail closed with no JSON output. This is bounded evidence from the supplied capture only. It does not establish that history is complete, that listed parent objects are present, where a commit originated, when it was pushed, or who verified or authored it. It does not verify Git identity and grants no repository access or authority.

Focused executable checks are available with:

```sh
dotnet run --project tests/AnythingBridge.Tests -c Release --no-build -- --git-log-inventory-tests-only
```
