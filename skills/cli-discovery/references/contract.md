# Offline discovery contract

`discover gh` reads executable metadata and returns a path and SHA-256 without launching `gh` or persisting state. `list` reads stored inventory without revalidating the executable. `register gh` writes or replaces the single inventory entry and requires explicit authorization.

`command-schema detect --executable <absolute-path>` fingerprints the selected file without launching it. PATH lookup is limited to explicitly supplied approved directories. Help/version capture launches the exact pinned executable and argv; require the matching current hash and `--confirm-code-execution`, write a new explicit capture file, and treat captured text as untrusted evidence. Nested help is a separate capture action.

Review schemas before registering/updating the explicit registry with `--reviewed`. Registry entries remain inventory-only and never authorize dispatch. Do not scan ambient directories, execute discovered commands, or infer adapters from help text. Detection and capture have finite path, size, time, and output bounds. Hashes identify bytes; they do not establish publisher trust or make launch atomic. Canonical details: [schema inventory](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/command-schema-inventory.md).
