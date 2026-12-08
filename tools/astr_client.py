"""Tiny GuluGuluStream receiver-side client for the test tools (protocol v2, with pairing).

Pairing code: taken from the GULUGULUSTREAM_CODE environment variable; when that isn't set and the tool runs
on the Mac that is sending, it is read from the Mac app's settings. The code is never printed.
"""
import hashlib
import hmac
import os
import secrets
import socket
import struct
import subprocess
import time

PORT = 47800
MAGIC = b"ASTR"
VERSION = 2
DISCOVER, ANNOUNCE, SUBSCRIBE, BYE, ACK = 0x01, 0x02, 0x03, 0x04, 0x05
VOLUME, SPEAKERS, CHOOSE_SPEAKERS, AUDIO, MIC = 0x06, 0x07, 0x08, 0x10, 0x11
TAG = 16
TRAILER = 4 + TAG
ALPHABET = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"


def header(kind):
    return MAGIC + bytes([kind, VERSION, 0, 0])


def normalize(code):
    out = []
    for c in code.upper():
        if c == "O":
            out.append("0")
        elif c in "IL":
            out.append("1")
        elif c in ALPHABET:
            out.append(c)
        elif c in " -_.":
            continue
        else:
            return None
    return "".join(out) if len(out) == 16 else None


def pairing_code():
    code = os.environ.get("GULUGULUSTREAM_CODE")
    if not code:
        try:
            code = subprocess.run(["defaults", "read", "com.gulugulustream.sender", "pairingCode"],
                                  capture_output=True, text=True, check=True).stdout.strip()
        except (OSError, subprocess.CalledProcessError):
            code = ""
    n = normalize(code)
    if n is None:
        raise SystemExit("no pairing code: set GULUGULUSTREAM_CODE (the code from the Mac menu, Pair a PC...)")
    return n


def pairing_key(code):
    return hashlib.sha256(b"AudioStream pairing v2:" + normalize(code).encode()).digest()


def seal(packet, counter, key):
    signed = packet + struct.pack("<I", counter)
    return signed + hmac.new(key, signed, hashlib.sha256).digest()[:TAG]


def open_packet(data, key):
    """Returns (header + body, counter) if the signature is valid, else None."""
    if len(data) < 8 + TRAILER:
        return None
    signed, tag = data[:-TAG], data[-TAG:]
    if not hmac.compare_digest(hmac.new(key, signed, hashlib.sha256).digest()[:TAG], tag):
        return None
    return signed[:-4], struct.unpack_from("<I", signed, len(signed) - 4)[0]


class Client:
    """Says hello, checks the Mac's ack, then sends keepalives every second (call tick() often)."""

    def __init__(self, host, name, code=None):
        self.host, self.name = host, name.encode()
        self.pairing = pairing_key(code or pairing_code())
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.bind(("0.0.0.0", 0))
        self.sock.settimeout(0.05)
        self.pc_nonce = secrets.token_bytes(16)
        self.session = None
        self.counter = 0
        self.flags = 0
        self.mac_name = None
        self.next_send = 0.0
        self.sock.sendto(header(DISCOVER), (host, PORT))

    @property
    def paired(self):
        return self.session is not None

    def send(self, packet):
        """Signs a control/mic packet with the connection key and sends it."""
        self.counter += 1
        self.sock.sendto(seal(packet, self.counter, self.session), (self.host, PORT))

    def tick(self):
        now = time.time()
        if now >= self.next_send:
            self.next_send = now + 1
            if self.session is None:
                hello = header(SUBSCRIBE) + bytes([0]) + self.pc_nonce + self.name
                self.sock.sendto(seal(hello, 0, self.pairing), (self.host, PORT))
            else:
                self.send(header(SUBSCRIBE) + bytes([1]) + self.pc_nonce + self.name)

    def receive(self):
        """Returns (type, body, address) for the next valid packet, or None."""
        try:
            data, addr = self.sock.recvfrom(4096)
        except socket.timeout:
            return None
        if data[:4] != MAGIC or len(data) < 8:
            return None
        kind = data[4]
        if kind == ANNOUNCE:            # unsigned; the Mac wants a (new) hello
            if self.mac_name is None:
                self.mac_name = data[8:].decode("utf-8", "replace")
            self.session = None
            self.next_send = 0
            return kind, data[8:], addr
        if kind == ACK and self.session is None:
            if len(data) < 8 + 1 + 16 + TRAILER:
                return None
            mac_nonce = data[9:25]
            key = hmac.new(self.pairing, b"session" + self.pc_nonce + mac_nonce, hashlib.sha256).digest()
            opened = open_packet(data, key)
            if opened is None:
                return None
            self.session, self.counter = key, 0
            self.next_send = 0             # confirm right away
        if self.session is None:
            return None
        opened = open_packet(data, self.session)
        if opened is None:
            return None
        body = opened[0][8:]
        if kind == ACK:
            self.flags = body[0]
            self.mac_name = body[17:].decode("utf-8", "replace")
        return kind, body, addr

    def close(self):
        if self.session is not None:
            self.send(header(BYE))
        self.sock.close()
