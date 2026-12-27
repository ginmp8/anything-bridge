"""Independently accept the exact Linux x64 package through scoped Streamable HTTP."""

import argparse
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import platform
import re
import secrets
import signal
import socket
import subprocess
import sys
import tempfile
import time
from urllib.parse import urlsplit

from linux_package_staging import stage_package
from package_cli_identity import verify_version_output

_stdio_spec = importlib.util.spec_from_file_location(
    "accept_linux_dotnet_mcp", Path(__file__).with_name("accept-linux-dotnet-mcp.py"))
if _stdio_spec is None or _stdio_spec.loader is None:
    raise RuntimeError("existing stdio acceptance helpers are unavailable")
_stdio_module = importlib.util.module_from_spec(_stdio_spec)
_stdio_spec.loader.exec_module(_stdio_module)
_fixed_command = _stdio_module._fixed_command

HOST = Path("/usr/share/dotnet/dotnet")
PROTO = "2025-11-25"
MAX_BODY = 65_536
MAX_HEADERS = 16_384
MAX_HEADER_LINE = 8_192
REQUEST_TIMEOUT = 8
GLOBAL_TIMEOUT = 40


def _unique(pairs):
    out = {}
    for key, value in pairs:
        if key in out:
            raise ValueError("duplicate JSON property")
        out[key] = value
    return out


def decode_json(data):
    if len(data) > MAX_BODY:
        raise ValueError("HTTP response body exceeded its bound")
    try:
        value = json.loads(data.decode("utf-8", "strict"), object_pairs_hook=_unique,
                           parse_constant=lambda _: (_ for _ in ()).throw(ValueError("invalid JSON constant")))
    except (UnicodeDecodeError, json.JSONDecodeError, ValueError) as error:
        raise ValueError("malformed JSON-RPC response") from error
    if not isinstance(value, dict) or value.get("jsonrpc") != "2.0":
        raise ValueError("invalid JSON-RPC envelope")
    if "method" in value or "id" not in value or set(value) - {"jsonrpc", "id", "result", "error"}:
        raise ValueError("unexpected JSON-RPC message")
    ident = value["id"]
    if ident is None or type(ident) not in {str, int}:
        raise ValueError("invalid JSON-RPC response ID")
    if ("result" in value) == ("error" in value):
        raise ValueError("invalid JSON-RPC response envelope")
    if "error" in value:
        error = value["error"]
        if not isinstance(error, dict) or type(error.get("code")) is not int or not isinstance(error.get("message"), str):
            raise ValueError("malformed JSON-RPC error")
    return value


def decode_sse(data):
    if len(data) > MAX_BODY:
        raise ValueError("SSE response body exceeded its bound")
    messages = []
    event = []
    total = 0
    for raw in data.splitlines(keepends=True):
        if len(raw) > MAX_HEADER_LINE:
            raise ValueError("oversized SSE line")
        line = raw.rstrip(b"\r\n")
        if not line:
            if event:
                joined = b"\n".join(event)
                if joined:
                    messages.append(decode_json(joined))
                event, total = [], 0
            continue
        if line.startswith(b":"):
            continue
        field, sep, value = line.partition(b":")
        if not sep:
            value = b""
        elif value.startswith(b" "):
            value = value[1:]
        if field == b"data":
            total += len(value)
            if total > MAX_BODY:
                raise ValueError("SSE event data exceeded its bound")
            event.append(value)
    if len(messages) != 1:
        raise ValueError("expected exactly one SSE JSON-RPC response")
    return messages[0]


class Wire:
    """Minimal bounded HTTP/1.1 client: literal IPv4, no proxy, redirects, or retries."""
    def __init__(self, port, token, owner_check=None):
        self.port, self.token = port, token
        self.owner_check = owner_check
        self.next_id = 1
        self.deadline = time.monotonic() + GLOBAL_TIMEOUT

    def _recv(self, conn, amount, deadline):
        remaining = min(REQUEST_TIMEOUT, deadline - time.monotonic())
        if remaining <= 0:
            raise TimeoutError("HTTP acceptance deadline expired")
        conn.settimeout(remaining)
        data = conn.recv(amount)
        if not data:
            raise ValueError("truncated HTTP response")
        return data

    @staticmethod
    def _stateless(headers):
        if "mcp-session-id" in headers:
            raise ValueError("stateless MCP server returned an unexpected session header")

    @staticmethod
    def _empty_notification(status, headers, buffered):
        if status != 202:
            raise ValueError("MCP notification did not return HTTP 202")
        if "transfer-encoding" in headers:
            if headers["transfer-encoding"].lower() != "chunked" or "content-length" in headers:
                raise ValueError("unsupported notification response framing")
            return "chunked"
        if headers.get("content-length") != "0" or buffered:
            raise ValueError("notification HTTP 202 had a nonempty body")
        return "empty"

    def _readline(self, conn, buffer, budget, deadline):
        while b"\r\n" not in buffer:
            if len(buffer) > budget:
                raise ValueError("oversized HTTP header line")
            buffer.extend(self._recv(conn, min(4096, budget + 2 - len(buffer)), deadline))
        end = buffer.index(b"\r\n")
        if end > budget:
            raise ValueError("oversized HTTP header line")
        line = bytes(buffer[:end])
        del buffer[:end + 2]
        return line

    def _read_exact(self, conn, buffer, size, deadline):
        while len(buffer) < size:
            buffer.extend(self._recv(conn, min(4096, size - len(buffer)), deadline))
        result = bytes(buffer[:size])
        del buffer[:size]
        return result

    def send(self, message, auth=True):
        body = json.dumps(message, separators=(",", ":"), ensure_ascii=False).encode("utf-8")
        if len(body) > MAX_BODY:
            raise ValueError("HTTP request body exceeded its bound")
        deadline = min(time.monotonic() + REQUEST_TIMEOUT, self.deadline)
        if self.owner_check and not self.owner_check():
            raise ValueError("selected loopback listener is no longer owned by the packaged child")
        # socket.create_connection receives a numeric literal; no URL resolver or proxy path.
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError("HTTP acceptance deadline expired before connecting")
        with socket.create_connection(("127.0.0.1", self.port), timeout=remaining) as conn:
            buffer = bytearray()
            headers = ["Host: 127.0.0.1:%d" % self.port,
                       "Accept: application/json, text/event-stream",
                       "Content-Type: application/json", "Connection: close",
                       "Content-Length: %d" % len(body)]
            if auth:
                headers.append("Authorization: Bearer " + self.token)
            if message.get("method") != "initialize":
                headers.append("MCP-Protocol-Version: " + PROTO)
            request = ("POST /mcp HTTP/1.1\r\n" + "\r\n".join(headers) + "\r\n\r\n").encode("ascii") + body
            if auth and self.owner_check and not self.owner_check():
                raise ValueError("selected loopback listener ownership changed before authorization")
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise TimeoutError("HTTP acceptance deadline expired before sending")
            conn.settimeout(remaining)
            conn.sendall(request)
            status_line = self._readline(conn, buffer, MAX_HEADER_LINE, deadline).decode("ascii", "strict")
            match = re.fullmatch(r"HTTP/1\.[01] ([0-9]{3}) [^\r\n]*", status_line)
            if not match:
                raise ValueError("malformed HTTP status")
            status = int(match.group(1))
            headers_map = {}
            used = len(status_line) + 2
            while True:
                line = self._readline(conn, buffer, MAX_HEADER_LINE, deadline)
                used += len(line) + 2
                if used > MAX_HEADERS:
                    raise ValueError("HTTP response headers exceeded their bound")
                if not line:
                    break
                if line[:1] in b" \t" or b":" not in line:
                    raise ValueError("malformed HTTP response header")
                key, value = line.split(b":", 1)
                name = key.decode("ascii", "strict").lower()
                if name in headers_map:
                    raise ValueError("duplicate HTTP response header")
                headers_map[name] = value.strip().decode("latin-1")
            self._stateless(headers_map)
            if status != 200:
                if status == 202:
                    framing = self._empty_notification(status, headers_map, buffer)
                    if framing == "chunked":
                        line = self._readline(conn, buffer, 128, deadline)
                        if line != b"0" or self._readline(conn, buffer, 128, deadline) != b"" or buffer:
                            raise ValueError("notification HTTP 202 had a nonempty body")
                return status, None, headers_map
            if "transfer-encoding" in headers_map:
                if headers_map["transfer-encoding"].lower() != "chunked" or "content-length" in headers_map:
                    raise ValueError("unsupported HTTP response framing")
                chunks, total, payload = [], 0, None
                content_type = headers_map.get("content-type", "").split(";", 1)[0].strip().lower()
                while True:
                    size_line = self._readline(conn, buffer, 128, deadline)
                    if b";" in size_line or not re.fullmatch(rb"[0-9A-Fa-f]+", size_line):
                        raise ValueError("invalid HTTP chunk size")
                    size = int(size_line, 16)
                    if size == 0:
                        if self._readline(conn, buffer, 128, deadline) != b"" or buffer:
                            raise ValueError("unexpected HTTP trailer")
                        break
                    if total + size > MAX_BODY:
                        raise ValueError("HTTP response body exceeded its bound")
                    chunk = self._read_exact(conn, buffer, size + 2, deadline)
                    if not chunk.endswith(b"\r\n"):
                        raise ValueError("truncated HTTP chunk")
                    data = chunk[:-2]
                    chunks.append(data)
                    if content_type == "text/event-stream" and payload is None:
                        total += len(data)
                        if total > MAX_BODY:
                            raise ValueError("HTTP response body exceeded its bound")
                        try:
                            payload = b"".join(chunks)
                            response = decode_sse(payload)
                        except ValueError:
                            payload = None
                        else:
                            if response["id"] != message.get("id"):
                                raise ValueError("unexpected JSON-RPC response ID")
                            return status, response, headers_map
                    else:
                        total += len(data)
                        if total > MAX_BODY:
                            raise ValueError("HTTP response body exceeded its bound")
                payload = b"".join(chunks)
            else:
                length = headers_map.get("content-length")
                if length is None or not length.isdecimal() or int(length) > MAX_BODY:
                    raise ValueError("missing, invalid, or oversized HTTP Content-Length")
                payload = self._read_exact(conn, buffer, int(length), deadline)
                if buffer:
                    raise ValueError("unexpected bytes after framed HTTP response body")
            content_type = headers_map.get("content-type", "").split(";", 1)[0].strip().lower()
            if content_type == "application/json":
                response = decode_json(payload)
            elif content_type == "text/event-stream":
                response = decode_sse(payload)
            else:
                raise ValueError("unsupported MCP response Content-Type")
            if response["id"] != message.get("id"):
                raise ValueError("unexpected JSON-RPC response ID")
            return status, response, headers_map

    def request(self, method, params=None):
        ident = self.next_id
        self.next_id += 1
        message = {"jsonrpc": "2.0", "id": ident, "method": method}
        if params is not None:
            message["params"] = params
        status, response, _ = self.send(message)
        if status != 200 or response is None:
            raise ValueError("MCP request failed with HTTP status %d" % status)
        return response

    def notify(self, method):
        message = {"jsonrpc": "2.0", "method": method}
        status, response, _ = self.send(message)
        if status != 202 or response is not None:
            raise ValueError(f"MCP notification did not return empty HTTP 202 (status {status})")


class Lifecycle:
    """Small client-side state guard for this fixed acceptance exchange."""
    def __init__(self):
        self.state = "new"
        self.call_count = 0

    def initialized(self, response):
        result = response.get("result")
        if (self.state != "new" or "error" in response or not isinstance(result, dict) or
                result.get("protocolVersion") != PROTO or not isinstance(result.get("capabilities"), dict) or
                not isinstance(result["capabilities"].get("tools"), dict)):
            raise ValueError("invalid initialization response or lifecycle order")
        self.state = "initialized"

    def notification_sent(self):
        if self.state != "initialized":
            raise ValueError("initialized notification was out of order")
        self.state = "ready"

    def listed(self, response):
        if self.state != "ready" or "error" in response or not isinstance(response.get("result"), dict):
            raise ValueError("tools/list was out of order or returned a protocol error")
        self.state = "listed"

    def calling(self):
        if self.state != "listed" or self.call_count:
            raise ValueError("tool call is out of order or would retry an uncertain call")
        self.call_count += 1


def _owned_listener(pid, port):
    try:
        owned = set()
        for item in Path(f"/proc/{pid}/fd").iterdir():
            try:
                target = os.readlink(item)
                found = re.fullmatch(r"socket:\[(\d+)\]", target)
                if found:
                    owned.add(found.group(1))
            except OSError:
                continue
        wanted = f"{port:04X}"
        for line in Path("/proc/net/tcp").read_text().splitlines()[1:]:
            parts = line.split()
            if len(parts) > 9 and parts[1] == "0100007F:" + wanted and parts[3] == "0A" and parts[9] in owned:
                return True
    except OSError:
        return False
    return False


def _run_fixed(command, cwd, home, timeout=10, limit=MAX_BODY):
    out, err = _fixed_command(command, cwd, home, timeout=timeout, stdout_limit=limit)
    if err:
        raise ValueError("fixed package command wrote unexpected stderr")
    return out


def accept(artifact_directory, build_sha):
    if not sys.platform.startswith("linux") or platform.machine() not in {"x86_64", "amd64"}:
        raise ValueError("acceptance requires Linux x64")
    if not HOST.is_file() or HOST.is_symlink() or HOST.resolve(strict=True) != HOST:
        raise ValueError("acceptance requires the regular standard /usr/share/dotnet/dotnet host")
    host_stat = HOST.stat()
    if not (host_stat.st_mode & 0o170000) == 0o100000 or not 0 < host_stat.st_size <= 128 * 1024 * 1024:
        raise ValueError("standard host is not a bounded regular file")
    if re.fullmatch(r"[0-9a-f]{40}", build_sha) is None:
        raise ValueError("expected build SHA must be 40 lowercase hexadecimal characters")
    with tempfile.TemporaryDirectory(prefix="anything-http-accept-") as temporary:
        root = Path(temporary)
        os.chmod(root, 0o700)
        extracted = stage_package(artifact_directory, build_sha, root / "package")
        apphost = extracted / "AnythingBridge.Cli"
        if not apphost.is_file() or apphost.is_symlink() or not os.access(apphost, os.X_OK):
            raise ValueError("verified archive has no regular executable Linux apphost")
        home = root / "home"
        home.mkdir(mode=0o700)
        version = _run_fixed([str(apphost), "--version"], extracted, home, limit=2048)
        verify_version_output(version.decode("utf-8", "strict"), build_sha)
        with HOST.open("rb") as host_file:
            host_bytes = host_file.read(host_stat.st_size + 1)
        if len(host_bytes) != host_stat.st_size:
            raise ValueError("standard host changed during fingerprinting")
        host_digest = hashlib.sha256(host_bytes).hexdigest()
        direct = _run_fixed([str(HOST), "--list-sdks"], HOST.parent, home, limit=16_384)
        expected = sorted(line for line in direct.decode("utf-8", "strict").splitlines() if line)
        if any(re.fullmatch(r"[^\s\[\]]+ \[[^\]\r\n]+\]", line) is None for line in expected):
            raise ValueError("standard host returned unexpected --list-sdks output")

        catalog = root / "catalog.json"
        grants = root / "scoped-grants.json"
        def cli(*args):
            _run_fixed([str(apphost), *map(str, args)], extracted, home, limit=16_384)
        cli("gateway-catalog", "init", str(catalog), "--confirm")
        registered = _run_fixed([str(apphost), "gateway-catalog", "register-dotnet", str(catalog),
                                 "sdk-inventory", host_digest, "--confirm"], extracted, home, limit=4096)
        try:
            entry = json.loads(registered.decode("utf-8", "strict"))
        except (UnicodeDecodeError, json.JSONDecodeError) as error:
            raise ValueError("catalog registration returned malformed identity") from error
        if (entry.get("id") != "sdk-inventory" or entry.get("kind") != "dotnet_sdk_inventory" or
                entry.get("sha256") != host_digest or entry.get("enabled") is not False or
                not isinstance(entry.get("generation"), str) or
                re.fullmatch(r"[0-9a-f]{32}", entry["generation"]) is None or
                re.fullmatch(r"[0-9a-f]{64}", entry.get("scopeFingerprint", "")) is None):
            raise ValueError("registered integration did not match the exact fixed inventory scope")
        cli("gateway-catalog", "enable", str(catalog), "sdk-inventory", "--confirm")

        tokens = [secrets.token_hex(32) for _ in range(4)]
        expiry = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(time.time() + 3600))
        clients = []
        for ident, token, scopes in (("http-a", tokens[0], True), ("http-b", tokens[1], True),
                                     ("http-empty", tokens[2], False), ("http-invalid-args", tokens[3], True)):
            client = {"id": ident, "tokenDigest": hashlib.sha256(bytes.fromhex(token)).hexdigest(),
                      "expiresUtc": expiry, "scopes": ([{"id": entry["id"], "generation": entry["generation"],
                                                          "scopeFingerprint": entry["scopeFingerprint"]}] if scopes else [])}
            clients.append(client)
        grants.write_text(json.dumps({"version": 1, "clients": clients}, separators=(",", ":")), encoding="utf-8")
        os.chmod(grants, 0o600)

        port = None
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as reserve:
            reserve.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 0)
            reserve.bind(("127.0.0.1", 0))
            port = reserve.getsockname()[1]
        command = [str(apphost), "serve-http-scoped", str(port), str(catalog), str(grants), "--confirm"]
        server = subprocess.Popen(command, cwd=extracted,
            env={"PATH": os.defpath, "HOME": str(home), "DOTNET_CLI_TELEMETRY_OPTOUT": "1"},
            stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
            start_new_session=True, close_fds=True)
        try:
            ready_deadline = time.monotonic() + 5
            while time.monotonic() < ready_deadline:
                if server.poll() is not None:
                    raise ValueError("packaged HTTP child exited before owning its listener")
                if _owned_listener(server.pid, port):
                    break
                time.sleep(0.02)
            else:
                raise TimeoutError("packaged HTTP child did not own the selected loopback port")

            # An unauthenticated request is deliberately sent only after child ownership is proven.
            owner_check = lambda: server.poll() is None and _owned_listener(server.pid, port)
            unauth = Wire(port, "", owner_check).send({"jsonrpc": "2.0", "id": 90, "method": "initialize",
                "params": {"protocolVersion": PROTO, "capabilities": {},
                           "clientInfo": {"name": "stdlib-http-acceptance", "version": "1"}}}, auth=False)
            if unauth[0] != 401:
                raise ValueError("missing bearer token was not rejected with HTTP 401")

            reports = []
            for token in tokens[:2]:
                client = Wire(port, token, owner_check)
                lifecycle = Lifecycle()
                init = client.request("initialize", {"protocolVersion": PROTO, "capabilities": {},
                    "clientInfo": {"name": "stdlib-http-acceptance", "version": "1"}})
                lifecycle.initialized(init)
                client.notify("notifications/initialized")
                lifecycle.notification_sent()
                listed = client.request("tools/list", {})
                lifecycle.listed(listed)
                toolset = listed.get("result", {}).get("tools") if "result" in listed else None
                if not isinstance(toolset, list) or len(toolset) != 1:
                    raise ValueError("authorized client did not see exactly one fixed tool")
                tool = toolset[0]
                if tool.get("name") != "sdk-inventory" or tool.get("inputSchema") != {
                        "type": "object", "properties": {}, "additionalProperties": False}:
                    raise ValueError("listed tool did not match the exact no-argument production contract")
                lifecycle.calling()
                called = client.request("tools/call", {"name": "sdk-inventory", "arguments": {}})
                if "error" in called or not isinstance(called.get("result"), dict) or called["result"].get("isError") is True:
                    raise ValueError("fixed inventory call returned a protocol or tool error")
                report = called["result"].get("structuredContent")
                inventory = report.get("inventory") if isinstance(report, dict) else None
                entries = inventory.get("sdks") if isinstance(inventory, dict) else None
                if (not isinstance(report, dict) or report.get("version") != 1 or
                        report.get("executableSha256") != host_digest or not isinstance(inventory, dict) or
                        set(inventory) != {"version", "source", "sdks"} or inventory.get("version") != 1 or
                        inventory.get("source") != "dotnet --list-sdks" or not isinstance(entries, list) or
                        any(not isinstance(item, dict) or set(item) != {"version", "basePath"} or
                            not all(isinstance(item[key], str) for key in ("version", "basePath")) for item in entries)):
                    raise ValueError("inventory result violated the fixed production shape")
                if sorted(f'{item["version"]} [{item["basePath"]}]' for item in entries) != expected:
                    raise ValueError("HTTP inventory differed from independent standard host output")
                reports.append(report)

            empty = Wire(port, tokens[2], owner_check)
            empty_lifecycle = Lifecycle()
            init = empty.request("initialize", {"protocolVersion": PROTO, "capabilities": {},
                "clientInfo": {"name": "stdlib-http-acceptance", "version": "1"}})
            empty_lifecycle.initialized(init)
            empty.notify("notifications/initialized")
            empty_lifecycle.notification_sent()
            denied_list = empty.request("tools/list", {})
            empty_lifecycle.listed(denied_list)
            if denied_list.get("result", {}).get("tools") != []:
                raise ValueError("zero-scope client received a visible integration")
            empty_lifecycle.calling()
            denied_call = empty.request("tools/call", {"name": "sdk-inventory", "arguments": {}})
            if "error" in denied_call or not isinstance(denied_call.get("result"), dict) or denied_call["result"].get("isError") is not True:
                raise ValueError("zero-scope client call was not returned as a tool denial")
            invalid = Wire(port, tokens[3], owner_check)
            invalid_lifecycle = Lifecycle()
            init = invalid.request("initialize", {"protocolVersion": PROTO, "capabilities": {},
                "clientInfo": {"name": "stdlib-http-acceptance", "version": "1"}})
            invalid_lifecycle.initialized(init)
            invalid.notify("notifications/initialized")
            invalid_lifecycle.notification_sent()
            listed = invalid.request("tools/list", {})
            invalid_lifecycle.listed(listed)
            invalid_lifecycle.calling()
            malformed = invalid.request("tools/call", {"name": "sdk-inventory", "arguments": {"unexpected": True}})
            expected_denial = {"isError": True, "content": [{"type": "text", "text":
                "The requested integration is unavailable or failed."}]}
            if malformed.get("result") != expected_denial or "error" in malformed:
                raise ValueError("invalid arguments did not return the exact production tool denial")
        finally:
            if server.poll() is None:
                os.killpg(server.pid, signal.SIGTERM)
                try:
                    server.wait(timeout=2)
                except subprocess.TimeoutExpired:
                    os.killpg(server.pid, signal.SIGKILL)
                    server.wait(timeout=2)
        final_stat = HOST.stat()
        if ((final_stat.st_dev, final_stat.st_ino, final_stat.st_size, final_stat.st_mtime_ns,
             final_stat.st_ctime_ns) != (host_stat.st_dev, host_stat.st_ino, host_stat.st_size,
                                         host_stat.st_mtime_ns, host_stat.st_ctime_ns) or
             hashlib.sha256(_read_bounded_host(host_stat.st_size)).hexdigest() != host_digest):
            raise ValueError("standard host changed during HTTP acceptance")
    print("Independent Linux package Streamable HTTP acceptance passed (exact scoped inventory, two clients)")


def _read_bounded_host(expected_size):
    with HOST.open("rb") as host_file:
        data = host_file.read(expected_size + 1)
    if len(data) != expected_size:
        raise ValueError("standard host changed size during bounded read")
    return data


def run_fixtures():
    good = b'{"jsonrpc":"2.0","id":3,"result":{"ok":true}}'
    assert decode_json(good)["id"] == 3
    assert decode_sse(b"event: message\ndata: " + good + b"\n\n")["id"] == 3
    assert decode_sse(b"data:\n\nevent: message\ndata: " + good + b"\n\n")["id"] == 3
    for incomplete in (b"data: " + good, b"data: {\"jsonrpc\":\"2.0\",\"id\":3,\"result\":{}}\n"):
        try:
            decode_sse(incomplete)
            raise AssertionError("unterminated SSE event passed")
        except ValueError:
            pass
    class DripClock:
        now = 0.0
    class Drip:
        def settimeout(self, timeout):
            pass
        def recv(self, amount):
            DripClock.now += 0.6
            return b"x"
    wire = Wire(1, "")
    real_monotonic = time.monotonic
    try:
        time.monotonic = lambda: DripClock.now
        buf = bytearray()
        try:
            while True:
                buf.extend(wire._recv(Drip(), 1, 1.0))
        except TimeoutError:
            assert DripClock.now >= 1.0
        else:
            raise AssertionError("slow-drip absolute deadline passed")
    finally:
        time.monotonic = real_monotonic
    try:
        Wire._empty_notification(202, {"content-length": "1"}, bytearray())
        raise AssertionError("nonempty notification body passed")
    except ValueError:
        pass
    try:
        Wire._stateless({"mcp-session-id": "unexpected"})
        raise AssertionError("unexpected session header passed")
    except ValueError:
        pass
    try:
        Wire(1, "", lambda: False).send({"jsonrpc": "2.0", "id": 1, "method": "initialize"})
        raise AssertionError("lost listener ownership passed")
    except ValueError:
        pass
    invalid_shape = {"isError": True, "content": [{"type": "text", "text":
        "The requested integration is unavailable or failed."}]}
    assert invalid_shape["isError"] is True and "error" not in {"result": invalid_shape}
    unknown = decode_json(b'{"jsonrpc":"2.0","id":5,"error":{"code":-32602,"message":"Unknown tool: \'unknown_tool\'"}}')
    assert unknown["error"] == {"code": -32602, "message": "Unknown tool: 'unknown_tool'"}
    wire_good = b'{"jsonrpc":"2.0","id":1,"result":{"ok":true}}'
    wire_bytes = (b"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\n"
                  b"Transfer-Encoding: chunked\r\n\r\n" +
                  ("%x\r\n" % len(b"event: message\ndata: " + wire_good + b"\n\n")).encode() +
                  b"event: message\ndata: " + wire_good + b"\n\n\r\n")
    class StreamingConn:
        def __init__(self):
            self.data = bytearray(wire_bytes)
        def settimeout(self, timeout):
            pass
        def sendall(self, data):
            pass
        def recv(self, amount):
            if not self.data:
                raise AssertionError("client waited for EOF or the terminating chunk")
            take = min(amount, 7, len(self.data))
            result = bytes(self.data[:take])
            del self.data[:take]
            return result
        def __enter__(self):
            return self
        def __exit__(self, *args):
            pass
    real_connect = socket.create_connection
    try:
        socket.create_connection = lambda *args, **kwargs: StreamingConn()
        streamed = Wire(1234, "").request("tools/list", {})
        assert streamed["id"] == 1
    finally:
        socket.create_connection = real_connect
    lifecycle = Lifecycle()
    try:
        lifecycle.listed({"jsonrpc": "2.0", "id": 1, "result": {"tools": []}})
        raise AssertionError("out-of-order list passed")
    except ValueError:
        pass
    try:
        lifecycle.initialized({"jsonrpc": "2.0", "id": 1, "result": {
            "protocolVersion": "2025-03-26", "capabilities": {"tools": {}}}})
        raise AssertionError("wrong protocol version passed")
    except ValueError:
        pass
    lifecycle.initialized({"jsonrpc": "2.0", "id": 1, "result": {
        "protocolVersion": PROTO, "capabilities": {"tools": {}}}})
    lifecycle.notification_sent()
    lifecycle.listed({"jsonrpc": "2.0", "id": 2, "result": {"tools": []}})
    lifecycle.calling()
    try:
        lifecycle.calling()
        raise AssertionError("uncertain tool call retry passed")
    except ValueError:
        pass
    for bad in (b"[]", b'{"jsonrpc":"2.0","id":1,"id":1,"result":{}}',
                b'{"jsonrpc":"2.0","id":1,"result":{},"error":{}}', b"x" * (MAX_BODY + 1)):
        try:
            decode_json(bad)
            raise AssertionError("invalid JSON fixture passed")
        except ValueError:
            pass
    for bad in (b"data: []\n\n", b"data: {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{}}\n\ndata: {\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{}}\n\n"):
        try:
            decode_sse(bad)
            raise AssertionError("invalid SSE fixture passed")
        except ValueError:
            pass
    parsed = urlsplit("http://127.0.0.1:1234/mcp")
    assert parsed.scheme == "http" and parsed.hostname == "127.0.0.1" and parsed.path == "/mcp"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("artifact_directory", nargs="?", type=Path)
    parser.add_argument("expected_build_sha", nargs="?")
    parser.add_argument("--fixtures-only", action="store_true")
    args = parser.parse_args()
    try:
        run_fixtures()
        if args.fixtures_only:
            print("HTTP acceptance inert fixtures passed")
            return
        sha = args.expected_build_sha or os.environ.get("BUILD_SHA", "")
        if args.artifact_directory is None:
            parser.error("artifact_directory is required unless --fixtures-only is selected")
        accept(args.artifact_directory, sha)
    except (OSError, ValueError, TimeoutError, subprocess.SubprocessError) as error:
        raise SystemExit(f"accept-linux-dotnet-http: {error}") from error


if __name__ == "__main__":
    main()
