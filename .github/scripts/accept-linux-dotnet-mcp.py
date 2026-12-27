"""Independently accept the exact, evidence-bound Linux x64 MCP package."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import selectors
import subprocess
import sys
import tempfile
import time

from linux_package_staging import stage_package
from package_cli_identity import verify_version_output

MAX_STDOUT = 256 * 1024
MAX_STDERR = 16 * 1024
MAX_FRAME = 64 * 1024
GLOBAL_TIMEOUT = 30
REQUEST_TIMEOUT = 8
HOST = Path("/usr/share/dotnet/dotnet")
PROTOCOL_VERSION = "2025-11-25"


def _unique(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate JSON property")
        result[key] = value
    return result


def _decode_frame(line):
    if len(line) > MAX_FRAME or not line.endswith(b"\n"):
        raise ValueError("MCP child returned an oversized or truncated JSONL frame")
    try:
        value = json.loads(line[:-1].decode("utf-8", "strict"), object_pairs_hook=_unique,
                           parse_constant=lambda _: (_ for _ in ()).throw(ValueError("invalid JSON constant")))
    except (UnicodeDecodeError, json.JSONDecodeError, ValueError) as error:
        raise ValueError("MCP child returned malformed JSONL") from error
    if not isinstance(value, dict):
        raise ValueError("MCP child returned a non-object JSON-RPC envelope")
    if value.get("jsonrpc") != "2.0":
        raise ValueError("MCP child returned an invalid JSON-RPC envelope")
    if "method" in value:
        if not isinstance(value["method"], str) or "id" in value:
            raise ValueError("MCP child sent an unexpected server request or notification")
        raise ValueError("MCP child sent an unexpected server notification")
    if "id" not in value or set(value) - {"jsonrpc", "id", "result", "error"}:
        raise ValueError("MCP child returned an invalid response envelope")
    if value["id"] is None or isinstance(value["id"], (dict, list)) or type(value["id"]) not in {str, int}:
        raise ValueError("MCP child returned an invalid response ID")
    if ("result" in value) == ("error" in value):
        raise ValueError("MCP child returned an invalid response envelope")
    if "error" in value:
        error = value["error"]
        if not isinstance(error, dict) or type(error.get("code")) is not int or not isinstance(error.get("message"), str):
            raise ValueError("MCP child returned a malformed JSON-RPC error")
    return value


class Session:
    def __init__(self, command, cwd, home, global_timeout=GLOBAL_TIMEOUT, raw=False, stdout_limit=MAX_STDOUT):
        self.process = subprocess.Popen(command, cwd=cwd,
            env={"PATH": os.defpath, "HOME": str(home), "DOTNET_CLI_TELEMETRY_OPTOUT": "1"},
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, bufsize=0)
        self.selector = selectors.DefaultSelector()
        self.stdout = bytearray()
        self.stderr = bytearray()
        self.lines = bytearray()
        self.seen_ids = set()
        self.deadline = time.monotonic() + global_timeout
        self.raw = raw
        self.stdout_limit = stdout_limit
        self.selector.register(self.process.stdout, selectors.EVENT_READ, "stdout")
        self.selector.register(self.process.stderr, selectors.EVENT_READ, "stderr")
        os.set_blocking(self.process.stdin.fileno(), False)

    def _read_ready(self, key):
        chunk = os.read(key.fileobj.fileno(), 4096)
        target = self.stdout if key.data == "stdout" else self.stderr
        limit = self.stdout_limit if key.data == "stdout" else MAX_STDERR
        if not chunk:
            self.selector.unregister(key.fileobj)
            key.fileobj.close()
            if key.data == "stdout" and self.lines:
                raise ValueError("MCP child ended with a truncated JSONL frame")
            return
        if len(target) + len(chunk) > limit:
            raise ValueError("MCP child exceeded cumulative output bound")
        target.extend(chunk)
        if key.data == "stdout" and not self.raw:
            self.lines.extend(chunk)
            if len(self.lines) > MAX_FRAME and b"\n" not in self.lines:
                raise ValueError("MCP child returned an oversized JSONL frame")

    def _next_frame(self, request_deadline):
        while True:
            newline = self.lines.find(b"\n")
            if newline >= 0:
                line = bytes(self.lines[:newline + 1])
                del self.lines[:newline + 1]
                frame = _decode_frame(line)
                ident = frame["id"]
                marker = json.dumps(ident, sort_keys=True, separators=(",", ":"))
                if marker in self.seen_ids:
                    raise ValueError("MCP child returned a duplicate response ID")
                self.seen_ids.add(marker)
                return frame
            now = time.monotonic()
            if now >= min(request_deadline, self.deadline):
                raise TimeoutError("MCP child exceeded request or global deadline")
            events = self.selector.select(min(request_deadline, self.deadline) - now)
            for key, _ in events:
                self._read_ready(key)
            if not self.selector.get_map() and self.process.poll() is not None:
                raise ValueError("MCP child closed stdout before the expected response")

    def request(self, request, timeout=REQUEST_TIMEOUT):
        if b"\n" in self.lines:
            raise ValueError("MCP child emitted an unsolicited response")
        encoded = (json.dumps(request, separators=(",", ":"), ensure_ascii=False) + "\n").encode("utf-8")
        if len(encoded) > MAX_FRAME:
            raise ValueError("MCP request exceeded frame bound")
        request_deadline = time.monotonic() + timeout
        view = memoryview(encoded)
        self.selector.register(self.process.stdin, selectors.EVENT_WRITE, "stdin")
        while view:
            now = time.monotonic()
            if now >= min(request_deadline, self.deadline):
                raise TimeoutError("MCP child exceeded request or global deadline")
            events = self.selector.select(min(request_deadline, self.deadline) - now)
            for key, _ in events:
                if key.data == "stdin":
                    try:
                        sent = os.write(self.process.stdin.fileno(), view[:4096])
                    except BrokenPipeError as error:
                        raise ValueError("MCP child closed stdin before request completion") from error
                    view = view[sent:]
                    if not view:
                        self.selector.unregister(self.process.stdin)
                    continue
                self._read_ready(key)
        response = self._next_frame(request_deadline)
        if response["id"] != request["id"]:
            raise ValueError("MCP child returned an unexpected response ID")
        return response

    def notify(self, request):
        encoded = (json.dumps(request, separators=(",", ":"), ensure_ascii=False) + "\n").encode("utf-8")
        view = memoryview(encoded)
        self.selector.register(self.process.stdin, selectors.EVENT_WRITE, "stdin")
        while view:
            now = time.monotonic()
            if now >= self.deadline:
                raise TimeoutError("MCP child exceeded global deadline")
            for key, _ in self.selector.select(self.deadline - now):
                if key.data == "stdin":
                    try:
                        sent = os.write(self.process.stdin.fileno(), view[:4096])
                    except BrokenPipeError as error:
                        raise ValueError("MCP child closed stdin during notification") from error
                    view = view[sent:]
                    if not view:
                        self.selector.unregister(self.process.stdin)
                    continue
                self._read_ready(key)

    def close(self, expected_exit=0):
        if self.process.stdin and not self.process.stdin.closed:
            self.process.stdin.close()
        while self.selector.get_map() or self.process.poll() is None:
            remaining = self.deadline - time.monotonic()
            if remaining <= 0:
                raise TimeoutError("MCP child exceeded global deadline while closing")
            if not self.selector.get_map():
                self.process.wait(timeout=remaining)
                break
            for key, _ in self.selector.select(remaining):
                self._read_ready(key)
        code = self.process.wait()
        if code != expected_exit:
            raise ValueError("MCP child exited unsuccessfully")
        if self.lines:
            raise ValueError("MCP child emitted an unsolicited or truncated response")
        self.selector.close()
        return code

    def abort(self):
        if self.process.poll() is None:
            self.process.kill()
        self.process.wait(timeout=5)
        self.selector.close()
        for stream in (self.process.stdin, self.process.stdout, self.process.stderr):
            if stream and not stream.closed:
                stream.close()



def _fixed_command(command, cwd, home, expected_exit=0, timeout=8, stdout_limit=MAX_STDOUT):
    """Bound raw fixed child output before buffering, never pass caller arguments."""
    session = Session(command, cwd, home, global_timeout=timeout, raw=True,
                      stdout_limit=stdout_limit)
    try:
        session.close(expected_exit=expected_exit)
        return bytes(session.stdout), bytes(session.stderr)
    except BaseException:
        session.abort()
        raise


def _call(session, ident, name, arguments):
    return session.request({"jsonrpc": "2.0", "id": ident, "method": "tools/call",
                            "params": {"name": name, "arguments": arguments}})


def _validate_initialize(response):
    result = response.get("result")
    if "error" in response or not isinstance(result, dict) or result.get("protocolVersion") != PROTOCOL_VERSION:
        raise ValueError("server did not negotiate the supported exact MCP protocol version")
    caps = result.get("capabilities")
    if not isinstance(caps, dict) or not isinstance(caps.get("tools"), dict):
        raise ValueError("server did not advertise the MCP tools capability")
    return result


def _tool_error(response, expected):
    if expected == "unknown":
        error = response.get("error")
        if (not isinstance(error, dict) or error.get("code") != -32602 or
                error.get("message") != "Unknown tool: 'unknown_tool'"):
            raise ValueError("Unknown-tool denial did not match the expected request error")
        return
    if expected != "arguments" or "error" in response:
        raise ValueError("Caller-argument denial must be a tool result")
    result = response.get("result")
    if (not isinstance(result, dict) or result.get("isError") is not True or
            result.get("content") != [{"type": "text", "text":
                "This tool takes no arguments; the local operator fixed the .NET host and operation."}]):
        raise ValueError("Caller-argument denial did not match the expected tool error")


def accept(artifact_directory, build_sha):
    if (not sys.platform.startswith("linux") or not HOST.is_file() or HOST.is_symlink() or
            HOST.resolve(strict=True) != HOST):
        raise ValueError("acceptance requires Linux and the regular standard /usr/share/dotnet/dotnet host")
    if re.fullmatch(r"[0-9a-f]{40}", build_sha) is None:
        raise ValueError("expected build SHA must be 40 lowercase hexadecimal characters")
    # The supplied expected SHA and sidecars establish consistency, not signature trust.
    # Use only an operator-selected trusted build/workflow source.
    with tempfile.TemporaryDirectory(prefix="anything-mcp-accept-") as temporary:
        root = Path(temporary)
        extracted = stage_package(artifact_directory, build_sha, root / "package")
        executable = extracted / "AnythingBridge.Cli"
        if not executable.is_file() or executable.is_symlink() or not os.access(executable, os.X_OK):
            raise ValueError("archive has no executable regular Linux CLI apphost")
        home = root / "dotnet-home"
        stdout, _ = _fixed_command([str(executable), "--version"], extracted, home,
                                   stdout_limit=2048)
        verify_version_output(stdout.decode("utf-8", "strict"), build_sha)

        host_digest = hashlib.sha256(HOST.read_bytes()).hexdigest()
        host_stat = HOST.stat()
        host_identity = (host_stat.st_dev, host_stat.st_ino, host_stat.st_mode, host_stat.st_size,
                         host_stat.st_mtime_ns, host_stat.st_ctime_ns)
        direct_runs = [_fixed_command([str(HOST), "--list-sdks"], HOST.parent, home,
                                      stdout_limit=16_384) for _ in range(2)]
        if direct_runs[0] != direct_runs[1]:
            raise ValueError("standard host --list-sdks output was not deterministic")
        host_after = HOST.stat()
        if ((host_after.st_dev, host_after.st_ino, host_after.st_mode, host_after.st_size,
             host_after.st_mtime_ns, host_after.st_ctime_ns) != host_identity or
                hashlib.sha256(HOST.read_bytes()).hexdigest() != host_digest):
            raise ValueError("standard host identity changed during direct inventory")
        expected_lines = sorted(line for line in direct_runs[0][0].decode("utf-8", "strict").splitlines() if line)
        if any(re.fullmatch(r"[^\s\[\]]+ \[[^\]\r\n]+\]", line) is None for line in expected_lines):
            raise ValueError("standard host --list-sdks returned an unexpected line")

        command = [str(executable), "serve-dotnet-sdk-inventory", host_digest, "--confirm"]
        session = Session(command, extracted, root / "app-home")
        try:
            init = session.request({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
                "protocolVersion": PROTOCOL_VERSION, "capabilities": {},
                "clientInfo": {"name": "stdlib-package-acceptance", "version": "1"}}})
            _validate_initialize(init)
            session.notify({"jsonrpc": "2.0", "method": "notifications/initialized"})

            listed = session.request({"jsonrpc": "2.0", "id": 2, "method": "tools/list", "params": {}})
            if "error" in listed or not isinstance(listed.get("result"), dict):
                raise ValueError("tools/list returned a JSON-RPC error or malformed result")
            tools = listed["result"].get("tools")
            if not isinstance(tools, list) or len(tools) != 1 or not isinstance(tools[0], dict):
                raise ValueError("tools/list did not return exactly one tool")
            tool = tools[0]
            if (tool.get("name") != "dotnet_sdk_inventory" or
                    tool.get("inputSchema") != {"type": "object", "properties": {}}):
                raise ValueError("tools/list did not return the production tool contract")

            good = _call(session, 3, "dotnet_sdk_inventory", {})
            if "error" in good or not isinstance(good.get("result"), dict) or good["result"].get("isError") is True:
                raise ValueError("inventory call returned a protocol or tool error")
            report = good["result"].get("structuredContent")
            if not isinstance(report, dict) or report.get("version") != 1 or report.get("executableSha256") != host_digest:
                raise ValueError("inventory result or pinned host digest did not match")
            inventory = report.get("inventory")
            entries = inventory.get("sdks") if isinstance(inventory, dict) else None
            if (not isinstance(entries, list) or set(inventory) != {"version", "source", "sdks"} or
                    inventory.get("version") != 1 or inventory.get("source") != "dotnet --list-sdks" or
                    any(not isinstance(item, dict) or set(item) != {"version", "basePath"} or
                        not isinstance(item["version"], str) or not isinstance(item["basePath"], str) for item in entries)):
                raise ValueError("structured inventory had an unexpected shape")
            if sorted(f'{item["version"]} [{item["basePath"]}]' for item in entries) != expected_lines:
                raise ValueError("structured inventory did not match independent pinned --list-sdks")

            _tool_error(_call(session, 4, "dotnet_sdk_inventory", {"unexpected": True}), "arguments")
            _tool_error(_call(session, 5, "unknown_tool", {}), "unknown")
            session.close()
        except BaseException:
            session.abort()
            raise

        wrong = "0" * 64 if host_digest != "0" * 64 else "1" * 64
        mismatch_out, mismatch_err = _fixed_command(
            [str(executable), "serve-dotnet-sdk-inventory", wrong, "--confirm"], extracted,
            home, expected_exit=2, timeout=5)
        if mismatch_out or not mismatch_err:
            raise ValueError("mismatched host pin was not rejected before stdio startup")
    print("Independent Linux package MCP acceptance passed (evidence-bound Debian archive consumer)")


def run_fixtures():
    def child(source):
        return [sys.executable, "-c", source]

    with tempfile.TemporaryDirectory(prefix="mcp-fixture-") as temporary:
        home = Path(temporary)
        source = r'''import json,sys
def read(): return json.loads(sys.stdin.buffer.readline())
init=read(); assert init["method"]=="initialize"
print(json.dumps({"jsonrpc":"2.0","id":init["id"],"result":{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"fixture","version":"1"}}}),flush=True)
note=read(); assert note["method"]=="notifications/initialized"
listed=read(); assert listed["method"]=="tools/list" and listed["id"]==2
print(json.dumps({"jsonrpc":"2.0","id":2,"result":{"tools":[{"name":"dotnet_sdk_inventory","inputSchema":{"type":"object","properties":{}}}]}}),flush=True)
call=read(); assert call["id"]==3 and call["params"]["name"]=="dotnet_sdk_inventory"
print(json.dumps({"jsonrpc":"2.0","id":3,"result":{"structuredContent":{"version":1,"executableSha256":"fixture","inventory":{"version":1,"source":"dotnet --list-sdks","sdks":[]}}}}),flush=True)
call=read(); assert call["id"]==4 and call["params"]["arguments"]=={"unexpected":True}
print(json.dumps({"jsonrpc":"2.0","id":4,"result":{"isError":True,"content":[{"type":"text","text":"This tool takes no arguments; the local operator fixed the .NET host and operation."}]}}),flush=True)
call=read(); assert call["id"]==5 and call["params"]["name"]=="unknown_tool"
print(json.dumps({"jsonrpc":"2.0","id":5,"error":{"code":-32602,"message":"Unknown tool: 'unknown_tool'"}}),flush=True)
assert sys.stdin.buffer.read()==b""
'''
        session = Session(child(source), Path.cwd(), home)
        try:
            init = session.request({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": PROTOCOL_VERSION}})
            _validate_initialize(init)
            session.notify({"jsonrpc": "2.0", "method": "notifications/initialized"})
            listed = session.request({"jsonrpc": "2.0", "id": 2, "method": "tools/list", "params": {}})
            assert listed["result"]["tools"][0]["inputSchema"] == {"type": "object", "properties": {}}
            for ident, params in ((3, {"name": "dotnet_sdk_inventory", "arguments": {}}),
                                  (4, {"name": "dotnet_sdk_inventory", "arguments": {"unexpected": True}}),
                                  (5, {"name": "unknown_tool", "arguments": {}})):
                response = session.request({"jsonrpc": "2.0", "id": ident, "method": "tools/call", "params": params})
                if ident > 3:
                    _tool_error(response, "arguments" if ident == 4 else "unknown")
            session.close()
        except BaseException:
            session.abort()
            raise

        bad_frames = [
            (b"{bad}\n", "malformed JSONL"),
            (b"[]\n", "non-object"),
            (b'{"jsonrpc":"2.0","id":1,"id":1,"result":{}}\n', "malformed JSONL"),
            (b'{"jsonrpc":"2.0","id":99,"result":{}}\n', "unexpected response ID"),
            (b'{"jsonrpc":"2.0","id":1,"error":{"code":"bad","message":"x"}}\n', "malformed JSON-RPC error"),
            (b"\xff\n", "malformed JSONL"),
            (b"x"*70000+b"\n", "oversized JSONL frame"),
            (b'{"jsonrpc":"2.0","id":1,"result":{}', "truncated JSONL frame"),
        ]
        for frame, expected_error in bad_frames:
            source = ("import sys;sys.stdin.buffer.readline();sys.stdout.buffer.write("
                      + repr(frame) + ");sys.stdout.flush()")
            # Compile before launch so a child syntax/startup failure cannot satisfy a protocol oracle.
            compile(source, "<inert-frame-fixture>", "exec")
            session = Session(child(source), Path.cwd(), home, global_timeout=2)
            try:
                session.request({"jsonrpc": "2.0", "id": 1, "method": "initialize"}, timeout=1)
                raise AssertionError("malformed fixture unexpectedly passed")
            except ValueError as error:
                if expected_error not in str(error):
                    raise
            finally:
                session.abort()

        for wrong, expected in (({"error":{"code":-32603,"message":"internal"}}, "unknown"),
                                ({"result":{"isError":True,"content":[]}}, "arguments")):
            try:
                _tool_error(wrong, expected)
                raise AssertionError("unrelated failure unexpectedly passed denial oracle")
            except ValueError:
                pass

        try:
            _validate_initialize({"jsonrpc": "2.0", "id": 1, "result": {
                "protocolVersion": "2025-03-26", "capabilities": {"tools": {}}}})
            raise AssertionError("unsupported protocol version unexpectedly passed")
        except ValueError as error:
            if "exact MCP protocol version" not in str(error):
                raise

        session = Session(child('import sys,json;sys.stdin.buffer.readline();r={"jsonrpc":"2.0","id":1,"result":{}};print(json.dumps(r),flush=True);sys.stdin.buffer.readline();print(json.dumps(r),flush=True)'), Path.cwd(), home)
        try:
            session.request({"jsonrpc": "2.0", "id": 1, "method": "initialize"})
            session.request({"jsonrpc": "2.0", "id": 2, "method": "tools/list"})
            raise AssertionError("duplicate response ID unexpectedly passed")
        except ValueError as error:
            if "duplicate response ID" not in str(error):
                raise
        finally:
            session.abort()

        session = Session(child('import sys,json;sys.stdin.buffer.readline();print(json.dumps({"jsonrpc":"2.0","id":1,"method":"server/request"}),flush=True)'), Path.cwd(), home)
        try:
            session.request({"jsonrpc": "2.0", "id": 1, "method": "initialize"})
            raise AssertionError("unexpected server request unexpectedly passed")
        except ValueError as error:
            if "unexpected server request" not in str(error):
                raise
        finally:
            session.abort()

        marker = home / "server-started"
        fixture_command = [sys.executable, "-c", "import pathlib,sys;\nif sys.argv[1] != sys.argv[2]: print('pin mismatch',file=sys.stderr); sys.exit(2)\npathlib.Path(sys.argv[3]).write_text('started')", "wrong", "expected", str(marker)]
        mismatch = subprocess.run(fixture_command, cwd=Path.cwd(), env={"PATH": os.defpath, "HOME": str(home)},
                                  stdin=subprocess.DEVNULL, capture_output=True, timeout=1, check=False)
        if mismatch.returncode != 2 or mismatch.stdout or not mismatch.stderr or marker.exists():
            raise AssertionError("mismatched pin fixture did not fail before MCP stdio startup")

        try:
            _fixed_command(child("import sys;sys.stdout.write('x'*4096);sys.stdout.flush()"),
                           Path.cwd(), home, stdout_limit=1024)
            raise AssertionError("raw command output limit unexpectedly passed")
        except ValueError as error:
            if "cumulative output bound" not in str(error):
                raise

        session = Session(child('import sys,time;sys.stdin.buffer.readline();time.sleep(2)'), Path.cwd(), home, global_timeout=0.2)
        try:
            session.request({"jsonrpc": "2.0", "id": 1, "method": "initialize"}, timeout=0.1)
            raise AssertionError("timeout fixture unexpectedly passed")
        except TimeoutError:
            pass
        finally:
            session.abort()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("artifact_directory", type=Path)
    parser.add_argument("expected_build_sha", nargs="?", help="40-character expected workflow commit SHA")
    args = parser.parse_args()
    build_sha = args.expected_build_sha or os.environ.get("BUILD_SHA", "")
    try:
        run_fixtures()
        accept(args.artifact_directory, build_sha)
    except (OSError, ValueError, TimeoutError, subprocess.SubprocessError) as error:
        raise SystemExit(f"accept-linux-dotnet-mcp: {error}") from error


if __name__ == "__main__":
    main()
