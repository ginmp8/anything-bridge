# Threat model and current limitations

The caller controls its environment and `PATH`; catalog contents and executable
files can be modified by local processes. The current program reads executable
bytes and writes a local catalog, but does not execute programs or listen on a
network. It does not interpret catalog entries as permissions.

The catalog is not tamper-proof. Normal user filesystem permissions are
required; concurrent non-cooperating writers and malicious filesystem links
are not defended against. Hashes neither authenticate a publisher nor prevent
replacement after discovery. Searching a hostile PATH or reading an untrusted
file may have side effects or block; use only directories controlled by the
current user or trusted administrators. There are no limits on executable
size, catalog size, or discovery time.

Before any process execution or network endpoint is added, design and test
authentication, per-client authorization and revocation, executable identity,
argument and resource restrictions, filesystem confinement, environment and
credential protection, bounded output, cancellation, and audit redaction.
Do not rely on agent instructions or catalog data to enforce these controls.
