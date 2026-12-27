# Passive Git status inventory

`anything inventory git-status` reads a supplied byte stream and parses Git's
documented `git status --porcelain=v1 -z` format. It never starts Git, visits a
repository, opens paths named in the capture, or changes grants, permissions, or
dispatch behavior.

The version 1 JSON result contains entries in capture order. Each entry has the
two status columns as `x` and `y`, a `kind` (`tracked`, `untracked`, or
`ignored`), a destination `path`, and nullable `originalPath`. For an ordinary
entry, both status columns are retained, including spaces. Porcelain `-z`
rename and copy records put the destination first and the original path in the
following NUL-delimited token. Paths remain JSON string values; spaces and
newlines are preserved. No path normalization or filesystem interpretation is
performed.

The parser accepts at most 1 MiB, 4,096 records, and 16 KiB per path, measured
in UTF-8 bytes. It requires complete NUL-terminated tokens and valid UTF-8.
The two status columns must be one of the documented porcelain v1 pairs:
tracked ` A`, ` M`, ` D`, ` T`, ` R`, ` C`, `M `, `MM`, `MT`, `MD`, `T `,
`TM`, `TT`, `TD`, `A `, `AM`, `AT`, `AD`, `D `, `R `, `RM`, `RT`, `RD`,
`C `, `CM`, `CT`, `CD`; unmerged `DD`, `AU`, `UD`, `UA`, `DU`, `AA`, `UU`;
untracked `??`; or ignored `!!`. Malformed/truncated data, unsupported status
pairs, oversized captures or paths, and repeated destination paths reject the
entire capture. Identical destinations are rejected even when their status
columns differ, because the result would otherwise have ambiguous records.
Empty input is a valid empty inventory. Git can omit copy records in ordinary
status output; the parser supports the documented copy record shape when
supplied.

The CLI consumes raw standard input bytes through the byte-stream inventory
dispatcher. The text-only offline inventory API explicitly rejects
`git-status` rather than decoding and re-encoding input, because text decoding
can replace invalid UTF-8 bytes and lose exact byte framing.

Exit codes are `0` for a valid inventory, `2` for wrong invocation, invalid,
unsupported, malformed, non-UTF-8, or oversized input, or non-redirected
standard input, and `1` for a standard input read failure or a standard output
write failure. Errors go to standard error; JSON goes to standard output.
Input and output I/O failures use distinct diagnostics.

To capture a repository, run Git separately and pipe its raw bytes to
`anything`:

```sh
git -C "$repo" status --porcelain=v1 -z --ignored=traditional | anything inventory git-status
```

The `--ignored=traditional` option includes ignored paths in Git's capture.
Without it, Git normally omits ignored entries. The second command consumes
only stdin, so this inventory remains passive and can also parse captures
produced elsewhere.
