# Reviewed integration Skill generator

`generate skill openapi <absolute-reviewed-contract-file>` renders one deterministic portable `SKILL.md` to stdout. The source must be a current, versioned reviewed OpenAPI contract accepted by the existing strict reader; the reader rechecks its source hash and typed operation before rendering. Output metadata, activation boundaries, prerequisites, limitations, the one tool name, typed parameter allowlist, response field allowlist, and contract/source versions are generated from fixed English text and safe fields from that verified contract. OpenAPI summaries and descriptions are never used as policy or included in the Skill.

```text
anything generate skill openapi /absolute/read-item.reviewed.json > SKILL.md
anything generate skill check-openapi /absolute/read-item.reviewed.json /absolute/SKILL.md
```

The check command reads only a canonical local regular file (bounded to 64 KiB) and compares its exact UTF-8 text with the deterministic current output. It succeeds only when the generated file matches; contract drift, malformed or unsupported contracts, unsafe names, and invalid Skill metadata fail closed. Review a diff after regeneration. Generation and checking do not install, register, start, grant, or execute an integration.

The generated Skill contains no local source path, origin, credential, authentication value, or operator-specific detail. It describes the reviewed MCP tool and its typed inputs. A separately valid OpenAPI grant is still required for calls. Unsupported OpenAPI semantics and authentication remain unsupported as described in [reviewed OpenAPI](reviewed-openapi.md).

## Generated MCP adapter Skills

`generate skill mcp <gh|dotnet>` renders a portable Skill from the canonical closed adapter contract returned by `GeneratedMcpContract.TryCreate`. Git requires an existing reviewed schema registry record and its stable identifier because the adapter accepts only the reviewed `rev-list` descriptor:

```text
anything generate skill mcp gh > SKILL.md
anything generate skill mcp dotnet > SKILL.md
anything generate skill mcp git /absolute/reviewed-schemas.json git-rev-list > SKILL.md
anything generate skill check-mcp gh /absolute/SKILL.md
anything generate skill check-mcp dotnet /absolute/SKILL.md
anything generate skill check-mcp git /absolute/reviewed-schemas.json git-rev-list /absolute/SKILL.md
```

The MCP Skill includes the exact declared tool name and input/output JSON schemas from the canonical generated contract. Git generation revalidates the registry record with `GeneratedMcpContract.TryCreateReviewedSchema` and includes only its safe schema identifier and schema digest. The Skill requires an operator-reviewed enabled scoped catalog entry, explicit consent, and a current grant. It does not launch or discover an adapter, mutate catalog or grants, expand permissions, install packages, or expose local paths or credentials. `check-mcp` performs an exact UTF-8 comparison against bounded local-file reads and rejects stale or edited output. Generation and checking have no adapter or credential side effects.

The official MCP SDK fixture checks that generated Skill schemas match the schemas actually exposed by the generated stdio server for `gh` and `dotnet`. The reviewed Git conversion fixture checks its descriptor provenance and generated Skill drift behavior. The Linux focused suites and complete portable suite exercise these checks; the real Windows Git HEAD probe requires a Windows host with standard Git for Windows.

The generator test validates frontmatter and policy fields, repeat output, exact drift matching, source drift and missing-contract denials. Its SDK integration invokes the existing authorized inert loopback fixture through the official `ModelContextProtocol.Client` SDK, verifies the real MCP tool metadata and response allowlist, and checks revocation.
