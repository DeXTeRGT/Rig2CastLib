#!/usr/bin/env python3
"""Passive-first diagnostic console for a WinKey-compatible raw TCP endpoint.

No bytes are sent unless --handshake is supplied or an interactive command is
entered. The built-in commands never enqueue CW text or key the transmitter.
"""

from __future__ import annotations

import argparse
import datetime as dt
import socket
import threading
import time


ADMIN_RESET = b"\x00\x01"
ADMIN_OPEN = b"\x00\x02"
ADMIN_CLOSE = b"\x00\x03"
READ_STATUS = b"\x15"


def timestamp() -> str:
    return dt.datetime.now().astimezone().isoformat(timespec="milliseconds")


def describe(data: bytes) -> str:
    parts: list[str] = []
    for value in data:
        if 32 <= value <= 126:
            parts.append(chr(value))
        else:
            parts.append(f"<0x{value:02X}>")
    return "".join(parts)


def explain_byte(value: int) -> str:
    if value == 23:
        return "WinKey host-open version 2.3"
    if 1 <= value < 0x80:
        return f"possible host-open version {value // 10}.{value % 10} (decimal {value})"
    if value & 0xE0 == 0x80:
        return f"speed-pot report, offset={value & 0x1F}"
    if value & 0xF8 == 0xC0:
        return ("status: "
                f"busy={bool(value & 0x04)} "
                f"break-in={bool(value & 0x02)} "
                f"buffer-almost-full={bool(value & 0x01)}")
    return "unclassified byte"


class Probe:
    def __init__(self, host: str, port: int, timeout: float, command_delay: float) -> None:
        self.command_delay = command_delay
        self._host = host
        self._port = port
        self._socket = socket.create_connection((host, port), timeout=timeout)
        self._socket.settimeout(0.25)
        self._stop = threading.Event()
        self._print_lock = threading.Lock()
        self._reader = threading.Thread(target=self._receive_loop, name="winkey-rx", daemon=True)

    def start(self) -> None:
        self.log("INFO", f"connected to {self._host}:{self._port}; passive receive mode")
        self._reader.start()

    def close(self) -> None:
        self._stop.set()
        try:
            self._socket.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass
        self._socket.close()
        self._reader.join(timeout=1)

    def log(self, direction: str, message: str) -> None:
        with self._print_lock:
            print(f"[{timestamp()}] {direction:<5} {message}", flush=True)

    def send(self, payload: bytes, label: str) -> None:
        self._socket.sendall(payload)
        self.log("TX", f"{label:<12} hex={payload.hex(' ')}  bytes={describe(payload)}")

    def handshake(self, variant: str) -> None:
        commands: list[tuple[bytes, str]] = []
        if variant == "clean":
            commands.append((ADMIN_CLOSE, "admin-close"))
        if variant in {"standard", "clean"}:
            commands.append((ADMIN_RESET, "admin-reset"))
        commands.append((ADMIN_OPEN, "admin-open"))
        self.log("INFO", f"starting {variant} handshake; delay={self.command_delay:.3f}s")
        for index, (payload, label) in enumerate(commands):
            self.send(payload, label)
            if index + 1 < len(commands):
                time.sleep(self.command_delay)

    def _receive_loop(self) -> None:
        while not self._stop.is_set():
            try:
                chunk = self._socket.recv(4096)
                if not chunk:
                    self.log("INFO", "remote endpoint closed the connection")
                    self._stop.set()
                    return
                self.log("RX", f"hex={chunk.hex(' ')}  bytes={describe(chunk)}")
                for value in chunk:
                    self.log("PARSE", f"0x{value:02X}: {explain_byte(value)}")
            except socket.timeout:
                continue
            except OSError as error:
                if not self._stop.is_set():
                    self.log("ERROR", f"receive failed: {error}")
                self._stop.set()
                return


HELP = """Commands (nothing is sent until you enter one):
  standard              Send admin-reset, then admin-open
  clean                 Send admin-close, admin-reset, then admin-open
  open                  Send admin-open only
  close                 Send admin-close only
  status                Request a WinKey status byte (use after successful open)
  raw HEX               Confirm, then send explicit hexadecimal bytes
  help                  Show this help
  quit                  Close TCP without sending a WinKey command

These built-in commands do not enqueue CW text or activate PTT.
"""


def interactive(probe: Probe) -> None:
    print(HELP)
    while True:
        try:
            words = input("winkey> ").strip().split()
        except (EOFError, KeyboardInterrupt):
            print()
            return
        if not words:
            continue
        command = words[0].lower()
        try:
            if command in {"quit", "exit"}:
                return
            if command == "help":
                print(HELP)
            elif command in {"standard", "clean", "open"}:
                probe.handshake(command)
            elif command == "close":
                probe.send(ADMIN_CLOSE, "admin-close")
            elif command == "status":
                probe.send(READ_STATUS, "read-status")
            elif command == "raw":
                if len(words) < 2:
                    raise ValueError("usage: raw HEX [HEX ...]")
                payload = bytes.fromhex(" ".join(words[1:]))
                if input(f"Send {len(payload)} unvalidated bytes? Type YES: ").strip() == "YES":
                    probe.send(payload, "raw")
            else:
                print("Unknown command. Enter 'help' for available commands.")
        except (ValueError, OSError) as error:
            probe.log("ERROR", str(error))


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Inspect a WinKey-compatible keyer through raw TCP.")
    parser.add_argument("host", help="raw TCP serial endpoint host or IP address")
    parser.add_argument("port", type=int, help="raw TCP serial endpoint port")
    parser.add_argument("--connect-timeout", type=float, default=5.0, help="TCP connection timeout in seconds")
    parser.add_argument("--command-delay", type=float, default=0.5, help="delay between handshake commands (default: 0.5 seconds)")
    parser.add_argument("--handshake", choices=["standard", "clean", "open"], help="send one explicit safe handshake")
    parser.add_argument("--listen-seconds", type=float, help="listen for this duration instead of opening the console")
    return parser.parse_args()


def main() -> int:
    args = parse_args()
    probe: Probe | None = None
    try:
        probe = Probe(args.host, args.port, args.connect_timeout, max(0, args.command_delay))
        probe.start()
        if args.handshake:
            probe.handshake(args.handshake)
        if args.listen_seconds is not None:
            time.sleep(max(0, args.listen_seconds))
        else:
            interactive(probe)
        return 0
    except (ConnectionError, OSError) as error:
        print(f"Connection error: {error}")
        return 1
    finally:
        if probe is not None:
            probe.close()


if __name__ == "__main__":
    raise SystemExit(main())
