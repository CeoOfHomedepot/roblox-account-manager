#!/usr/bin/env python3
"""Writes protocol-vectors.txt: frames and keys worked out here, independently of the relay's own code.

The relay's tests check that it produces exactly these bytes, and so will the tests of any client. If the two ever
disagree, one of them has the wire format wrong. Run from the relay-server directory:  python tools/make-vectors.py
"""
import base64
import hashlib
import hmac
import struct

MAGIC, VERSION, TAG = 0xD7, 2, 16


def user_key(master: bytes, user: int) -> bytes:
    return hmac.new(master, b"ram-relay/user-key/v2" + struct.pack(">I", user), hashlib.sha256).digest()


def frame(key: bytes, kind: int, path: int, user: int, session: int, sequence: int, time: int, address: str, port: int, exit: int, payload: bytes) -> bytes:
    a, b, c, d = (int(part) for part in address.split("."))
    header = struct.pack(">BBBBIQII4BHH", MAGIC, VERSION, kind, path, user, session, sequence, time, a, b, c, d, port, exit)

    assert len(header) == 32

    return header + payload + hmac.new(key, header + payload, hashlib.sha256).digest()[:TAG]


master = bytes(range(32))
key = user_key(master, 42)

lines = [
    "# Made by tools/make-vectors.py. Do not edit: change the script and run it again.",
    "master_key = " + base64.b64encode(master).decode(),
    "user = 42",
    "token = " + base64.b64encode(struct.pack(">I", 42) + key).decode(),
    "relay_token_key = " + user_key(master, 0).hex(),
    # type 1 (client data), path 1, to 128.116.1.2:55000 through exit 3
    "client_data = " + frame(key, 1, 1, 42, 0x0123456789ABCDEF, 7, 1_800_000_000, "128.116.1.2", 55000, 3, b"hello").hex(),
    # type 2 (relay data), path 0, from the same server
    "relay_data = " + frame(key, 2, 0, 42, 0x0123456789ABCDEF, 9, 1_800_000_123, "128.116.1.2", 55000, 3, bytes(range(40))).hex(),
    # type 3 (ping) carrying eight bytes, and type 6 (close) carrying nothing
    "ping = " + frame(key, 3, 2, 42, 0x0123456789ABCDEF, 1, 1_800_000_000, "0.0.0.0", 0, 3, b"\x00\x01\x02\x03\x04\x05\x06\x07").hex(),
    "close = " + frame(key, 6, 0, 42, 0x0123456789ABCDEF, 0, 1_800_000_000, "0.0.0.0", 0, 3, b"").hex(),
]

with open("protocol-vectors.txt", "w", newline="\n") as output:
    output.write("\n".join(lines) + "\n")

print("\n".join(lines))
