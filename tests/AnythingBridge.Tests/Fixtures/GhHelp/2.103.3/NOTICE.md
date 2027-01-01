# GitHub CLI help fixture attribution

These fixtures contain local help output captured from the official GitHub CLI `v2.103.3` binary. The GitHub CLI source repository is distributed under the MIT License; its copyright and permission notice is preserved in [`UPSTREAM-MIT-LICENSE.txt`](UPSTREAM-MIT-LICENSE.txt).

The fixtures are used only for offline parser tests. Each packaged output removes exactly one terminal LF byte from its raw capture to drop the final empty line; no other normalization is applied. The original raw captures remain unchanged in the task handoff output folder. Raw and packaged digests, capture conditions, and privacy review are recorded in [`CAPTURE-PROVENANCE.md`](CAPTURE-PROVENANCE.md). The local `.gitattributes` file preserves the packaged fixture bytes across Git checkout settings.
