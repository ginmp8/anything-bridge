# Roadmap

This is a plan, not a claim of implemented functionality.

1. Establish safe, bounded discovery and change detection, with explicit trust
   decisions and adversarial tests.
2. Design a deny-by-default authorization and isolated execution model that
   handles executable replacement, arguments, resources, cancellation, output,
   credentials and auditing across supported operating systems.
3. Implement a small, explicitly authorized GitHub CLI operation and verify
   it against the real backend.
4. Add an authenticated loopback Streamable HTTP gateway using the official
   MCP SDK, then test interoperability with a real MCP client.
5. Add validated integration reuse, portable skills, additional backends,
   generators and release infrastructure incrementally.

The reference projects listed in the issue have not yet been comprehensively
reviewed for source, licenses, dependencies and security boundaries; no
implementation has been copied from them.
