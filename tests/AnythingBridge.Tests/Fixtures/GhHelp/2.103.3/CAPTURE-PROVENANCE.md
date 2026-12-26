# GitHub CLI 2.103.3 help capture

- Binary: official installed `gh.exe`, version `2.103.3` (`2026-10-26`).
- Host and output conditions: Windows NT `10.0.19045.0`, locale `pt-BR`, PowerShell `7.6.9`, console encoding UTF-8.
- Commands: `gh --help`, `gh repo --help`, and `gh repo view --help`. All exited `0` and wrote no stderr. `gh --version` was queried locally to record the version.
- Capture: stdout was saved as UTF-8 without a byte-order mark. The raw capture sizes and digests refer to stdout before fixture normalization.
- Packaging normalization: exactly one terminal LF byte was removed from each packaged fixture to remove the final empty line. No other byte or line normalization was applied. The parser-relevant output is unchanged.
- Scope: no repository-view command, authentication, API request, repository path, or external host call was used through `gh`.
- Privacy review: there is no local or personal machine, account, customer repository, or credential data. The only repository-shaped text is the generic upstream example `cli/cli` in root help.

| Fixture | Raw bytes | Raw SHA-256 | Packaged bytes | Packaged SHA-256 |
| --- | ---: | --- | ---: | --- |
| `gh-root-help.txt` | 2716 | `5665CC62DABE5ED7BE4D26714E79E4EBC645C1CA6BF56BD81499BF68BD94B474` | 2715 | `B0415CD32B831CBFE5F6720A4D6E087E728D91AE841E569E76A7022D81192366` |
| `gh-repo-help.txt` | 1508 | `BB90C303AE3D487B3801F5D63A04CB0D02F921545F233F7BC3FCEB87C3EFE1C3` | 1507 | `2B3CD62F6C233B9232919369559CDAF949B9B0C347F03AA28859AC46FE795228` |
| `gh-repo-view-help.txt` | 2115 | `160742B7BD41EEA4AD86AF81A0A9795C304A239A5B06DB186295918EE343791A` | 2114 | `2D53F4348ACE8D4DEE1AB5072F8241E4FF34EF5A23894AA6D8E9EFDAADB30E49` |

GitHub CLI is distributed under MIT. The copyright and permission notice is included in [`UPSTREAM-MIT-LICENSE.txt`](UPSTREAM-MIT-LICENSE.txt).
