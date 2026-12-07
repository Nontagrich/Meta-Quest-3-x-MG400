"""state_publisher.py - READ-ONLY state stream for the Digital Twin (a minimal WebSocket server, standard library only).

    ws://localhost:8765     text frames, one JSON object per frame, about 15 per second
    first frame             {"type": "hello", ...}  the taught points (once, on connect)
    every other frame       {"type": "state", ...}

There is no control at all: everything a client sends is ignored (only ping / close frames are answered). The server
itself never lets a client reach the robot. Cost when nobody is connected: one sleeping thread and nothing else (the
state is not even built). A slow or stuck client is dropped by its own writer thread and can never delay the robot code,
because the robot threads only ever call `StatePublisher.has_clients` (a flag) and the publisher thread reads from them.
"""

from __future__ import annotations

import base64
import hashlib
import json
import select
import socket
import struct
import threading
import time

GUID = b"258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
SEND_TIMEOUT_S = 1.0


def _frame(opcode: int, payload: bytes) -> bytes:
    head = bytes([0x80 | opcode])
    n = len(payload)
    if n < 126:
        head += bytes([n])
    elif n < 65536:
        head += bytes([126]) + struct.pack(">H", n)
    else:
        head += bytes([127]) + struct.pack(">Q", n)
    return head + payload


class _Conn:
    """One WebSocket client: a reader (answers ping/close, ignores the rest) and a writer that always sends the newest frame."""

    def __init__(self, sock: socket.socket, addr, publisher: "StatePublisher"):
        self.sock, self.addr, self.pub = sock, addr, publisher
        self.alive = True
        self._cond = threading.Condition()
        self._pending: list = []              # frames that must be delivered (hello)
        self._latest = None                   # the newest state frame (older ones are skipped for a slow client)
        self._send_lock = threading.Lock()

    def put(self, data: bytes, keep_all: bool = False) -> None:
        """keep_all: a frame that must be delivered (hello); otherwise only the NEWEST state frame is kept."""
        with self._cond:
            if keep_all:
                self._pending.append(data)
            else:
                self._latest = data
            self._cond.notify()

    def close(self) -> None:
        self.alive = False
        try:
            self.sock.close()
        except OSError:
            pass
        with self._cond:
            self._cond.notify_all()

    def _send_raw(self, data: bytes) -> None:
        """Send everything within SEND_TIMEOUT_S, else raise (a stuck client is dropped; the reader keeps a blocking recv)."""
        with self._send_lock:
            deadline = time.monotonic() + SEND_TIMEOUT_S
            view = memoryview(data)
            while view:
                left = deadline - time.monotonic()
                if left <= 0:
                    raise OSError("slow client")
                _, writable, _ = select.select([], [self.sock], [], left)
                if not writable:
                    raise OSError("slow client")
                sent = self.sock.send(view)
                view = view[sent:]

    def writer(self) -> None:
        try:
            while self.alive and self.pub.running:
                with self._cond:
                    while not self._pending and self._latest is None and self.alive and self.pub.running:
                        self._cond.wait(0.5)
                    frames, self._pending = self._pending, []
                    if self._latest is not None:
                        frames.append(self._latest)
                        self._latest = None
                for frame in frames:
                    self._send_raw(frame)
        except OSError:
            pass
        finally:
            self.pub._drop(self)

    def reader(self) -> None:
        try:
            while self.alive and self.pub.running:
                head = self._recv(2)
                if head is None:
                    break
                opcode = head[0] & 0x0F
                masked = bool(head[1] & 0x80)
                n = head[1] & 0x7F
                if n == 126:
                    n = struct.unpack(">H", self._recv(2) or b"\0\0")[0]
                elif n == 127:
                    n = struct.unpack(">Q", self._recv(8) or b"\0" * 8)[0]
                mask = self._recv(4) if masked else b""
                payload = self._recv(n) if n else b""
                if payload is None or (masked and mask is None):
                    break
                if masked and payload:
                    payload = bytes(b ^ mask[i % 4] for i, b in enumerate(payload))
                if opcode == 0x8:                     # close
                    break
                if opcode == 0x9:                     # ping -> pong
                    self._send_raw(_frame(0xA, payload[:125]))
                # text / binary / pong from a client: ignored (read-only stream)
        except OSError:
            pass
        finally:
            self.pub._drop(self)

    def _recv(self, n: int):
        data = b""
        while len(data) < n:
            chunk = self.sock.recv(n - len(data))
            if not chunk:
                return None
            data += chunk
        return data


class StatePublisher:
    def __init__(self, build_state, build_hello, hz: float = 15.0, log=None):
        self.build_state, self.build_hello = build_state, build_hello
        self.period = 1.0 / hz
        self.log = log or (lambda text: None)
        self.running = False
        self.conns: list[_Conn] = []
        self._lock = threading.Lock()
        self._wake = threading.Event()
        self._server: socket.socket | None = None
        self.port = 0

    @property
    def has_clients(self) -> bool:
        return bool(self.conns)

    # -- lifecycle ------------------------------------------------------------------------------------------------
    def start(self, host: str, port: int) -> int:
        server = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        server.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        server.bind((host, port))
        server.listen(5)
        server.settimeout(0.5)
        self._server = server
        self.port = server.getsockname()[1]
        self.running = True
        threading.Thread(target=self._accept, daemon=True, name="twin-accept").start()
        threading.Thread(target=self._publish, daemon=True, name="twin-publish").start()
        return self.port

    def stop(self) -> None:
        self.running = False
        self._wake.set()
        if self._server is not None:
            try:
                self._server.close()
            except OSError:
                pass
        with self._lock:
            conns, self.conns = self.conns, []
        for c in conns:
            c.close()

    # -- internals ------------------------------------------------------------------------------------------------
    def _accept(self) -> None:
        while self.running:
            try:
                sock, addr = self._server.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            threading.Thread(target=self._handshake, args=(sock, addr), daemon=True, name="twin-client").start()

    def _handshake(self, sock: socket.socket, addr) -> None:
        try:
            sock.settimeout(5.0)
            data = b""
            while b"\r\n\r\n" not in data and len(data) < 16384:
                chunk = sock.recv(4096)
                if not chunk:
                    sock.close()
                    return
                data += chunk
            text = data.decode("latin-1")
            headers = {}
            for line in text.split("\r\n")[1:]:
                if ":" in line:
                    k, v = line.split(":", 1)
                    headers[k.strip().lower()] = v.strip()
            key = headers.get("sec-websocket-key")
            if not key or "websocket" not in headers.get("upgrade", "").lower():
                body = b"This is the read-only robot state stream (WebSocket)."
                sock.sendall(b"HTTP/1.1 426 Upgrade Required\r\nContent-Length: %d\r\nConnection: close\r\n\r\n" % len(body) + body)
                sock.close()
                return
            accept = base64.b64encode(hashlib.sha1(key.encode() + GUID).digest()).decode()
            sock.sendall(("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                          f"Sec-WebSocket-Accept: {accept}\r\n\r\n").encode())
            sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        except OSError:
            try:
                sock.close()
            except OSError:
                pass
            return
        conn = _Conn(sock, addr, self)
        try:
            conn.put(_frame(0x1, json.dumps(self.build_hello(), separators=(",", ":")).encode()), keep_all=True)
        except Exception as exc:        # noqa: BLE001
            self.log(f"twin: hello failed: {exc}")
        with self._lock:
            self.conns.append(conn)
        self.log(f"Digital Twin client connected from {addr[0]}:{addr[1]} ({len(self.conns)} connected)")
        self._wake.set()
        threading.Thread(target=conn.writer, daemon=True, name="twin-writer").start()
        sock.settimeout(None)               # the reader blocks in recv; sends are bounded by select in _send_raw
        threading.Thread(target=conn.reader, daemon=True, name="twin-reader").start()

    def _drop(self, conn: _Conn) -> None:
        with self._lock:
            known = conn in self.conns
            if known:
                self.conns.remove(conn)
        conn.close()
        if known:
            self.log(f"Digital Twin client disconnected ({len(self.conns)} connected)")

    def _publish(self) -> None:
        while self.running:
            if not self.conns:
                self._wake.wait(0.5)             # nobody connected: sleep, build nothing
                self._wake.clear()
                continue
            t0 = time.monotonic()
            try:
                frame = _frame(0x1, json.dumps(self.build_state(), separators=(",", ":")).encode())
            except Exception as exc:        # noqa: BLE001
                self.log(f"twin: state build failed: {type(exc).__name__}: {exc}")
                frame = None
            if frame is not None:
                with self._lock:
                    conns = list(self.conns)
                for c in conns:
                    c.put(frame)
            delay = self.period - (time.monotonic() - t0)
            if delay > 0:
                time.sleep(delay)
