# NuGet dependency provenance evidence

`.github/scripts/dependency_provenance.py` creates a deterministic, offline evidence document from one explicitly selected NuGet version 2 lockfile and one explicitly selected package cache root. Product and test dependencies are separate invocations. The script does not locate a cache, contact a feed, install dependencies, execute package content, extract archives, or read credentials or logs.

```sh
python3 .github/scripts/dependency_provenance.py \
  --kind product \
  --lockfile src/AnythingBridge.Cli/packages.lock.json \
  --cache-root /path/to/a/sanitized/nuget-cache > product-dependency-evidence.json

python3 .github/scripts/dependency_provenance.py \
  --kind test \
  --lockfile tests/AnythingBridge.Tests/packages.lock.json \
  --cache-root /path/to/a/sanitized/nuget-cache > test-dependency-evidence.json
```

The output format is `nuget-dependency-evidence/1`, a bounded dependency evidence format rather than a release SBOM. It records known package IDs, exact resolved versions, lockfile direct/transitive/central-transitive relationships and dependency edges whose package IDs are also known in that target. Project entries are listed separately with no package hash. Unsupported entry types and missing package content hashes fail closed. Dependency edges not represented by a package node are reported separately. Output is compact JSON with sorted keys and stable record ordering.

For each package, the script hashes the raw `.nupkg` bytes with SHA-512 and separately reports the cache `.nupkg.sha512` value, its presence/validity, and whether it equals the raw archive hash. It separately reports the lockfile `contentHash` and `.nupkg.metadata` `contentHash`, plus whether those cached unsigned-content values agree. These are distinct observations: NuGet's package content hash excludes signature material, while the raw archive hash changes when a signature is added or changed. An unsigned cached content-hash agreement is not independent content verification and is not signature verification. See NuGet's [package metadata documentation](https://github.com/NuGet/Home/wiki/Nupkg-Metadata-File) and [`PackageArchiveReader`](https://github.com/NuGet/NuGet.Client/blob/dev/src/NuGet.Core/NuGet.Packaging/PackageArchiveReader.cs).

The script reads only the bounded top-level nuspec from each archive. It requires the nuspec ID and version to match the lock entry exactly. It reports a nuspec license expression as metadata, or the SHA-256 of a license file reached through an exact safe relative ZIP entry. A missing or legacy URL-only license declaration is `unknown`; no license URL or license text is emitted. This is evidence capture, not legal advice or a license conclusion. Nuspec fields are described in the [NuGet nuspec reference](https://learn.microsoft.com/en-us/nuget/reference/nuspec).

## Input and safety bounds

- The lockfile must be a regular file no larger than 2 MiB, JSON without duplicate object keys, and version 2. At most 512 recognized package and project records are accepted.
- Package IDs and resolved versions must be safe single path segments. Cache package paths use NuGet's lowercase ID/version layout. Cache files must be regular, bounded files contained under the supplied root; symlink paths, traversal, special files, and unsafe ZIP entry names are rejected.
- Each archive is at most 128 MiB, has at most 20,000 central-directory entries, and has bounded individual entry sizes. No member is extracted. The top-level nuspec and any declared license file are read directly with size limits.
- XML is size-bounded, rejects DTD and entity declarations, and is limited to 64 nesting levels. Duplicate nuspec fields used for identity or license evidence are rejected.
- File descriptors are opened read-only, with nonblocking/no-follow flags where provided. On platforms with directory-relative no-follow support, cache file opens anchor every parent component; on other platforms prior path checks still have a same-user rename race. The tool never writes within the cache or lockfile locations.

The result does not attest to signatures, publishers, archive authenticity, dependency restore behavior, vulnerability status, license compliance, or release completeness. In particular, do not describe it as a full release SBOM or as proof that a package is safe.

## Reproducibility

Run the synthetic, offline checks with:

```sh
python3 .github/scripts/dependency_provenance_fixtures.py
```

The fixtures build temporary synthetic lockfiles and package archives. They cover deterministic output, unsigned content-hash versus raw archive-hash distinction, missing and tampered cache hash sidecars, lock/cache content-hash mismatch, project entries, known dependency edges, license expression/file/unknown evidence, unsafe lock paths, duplicate nuspec metadata, and oversized/deep XML inputs. They do not access a real package cache or network.

## Pinned local evidence

On Debian with the lockfiles at 791a273 (unchanged in the metadata-history commit), the offline tool classified all four product package entries and thirteen test package entries, plus one local project reference. Each package raw archive SHA-512 matched its own cache sidecar and each cached unsigned content hash matched its lock entry. The product license declarations were one MIT and three Apache-2.0; test declarations were ten MIT and three Apache-2.0. This is not an independent verification of the lock content hash or signatures, and the product and test counts overlap. Synthetic fixtures run in the existing hosted build matrix without accessing the package cache.
