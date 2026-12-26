# Reviewed integration Skill generator

`generate skill openapi <absolute-reviewed-contract-file>` renders one deterministic portable `SKILL.md` to stdout. The source must be a current, versioned reviewed OpenAPI contract accepted by the existing strict reader; the reader rechecks its source hash and typed operation before rendering. Output metadata, activation boundaries, prerequisites, limitations, the one tool name, typed parameter allowlist, response field allowlist, and contract/source versions are generated from fixed English text and safe fields from that verified contract. OpenAPI summaries and descriptions are never used as policy or included in the Skill.

```text
anything generate skill openapi /absolute/read-item.reviewed.json > SKILL.md
anything generate skill check-openapi /absolute/read-item.reviewed.json /absolute/SKILL.md
```

The check command reads only a canonical local regular file (bounded to 64 KiB) and compares its exact UTF-8 text with the deterministic current output. It succeeds only when the generated file matches; contract drift, malformed or unsupported contracts, unsafe names, and invalid Skill metadata fail closed. Review a diff after regeneration. Generation and checking do not install, register, start, grant, or execute an integration.

The generated Skill contains no local source path, origin, credential, authentication value, or operator-specific detail. It describes the reviewed MCP tool and its typed inputs. A separately valid OpenAPI grant is still required for calls. Unsupported OpenAPI semantics and authentication remain unsupported as described in [reviewed OpenAPI](reviewed-openapi.md).

The generator test validates frontmatter and policy fields, repeat output, exact drift matching, source drift and missing-contract denials. Its SDK integration invokes the existing authorized inert loopback fixture through the official `ModelContextProtocol.Client` SDK, verifies the real MCP tool metadata and response allowlist, and checks revocation.
