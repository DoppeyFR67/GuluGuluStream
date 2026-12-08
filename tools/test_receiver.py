#!/usr/bin/env python3
"""Minimal GuluGuluStream receiver for testing the Mac sender without Windows.

Pairs with the sender, records for a few seconds and prints packet / level stats. Nothing is played.
Usage: python3 tools/test_receiver.py [host] [seconds] [out.wav]
Pairing code: GULUGULUSTREAM_CODE, or (on the sending Mac) read from the app's settings. See astr_client.py.
"""
import struct
import sys
import time
import wave

from astr_client import AUDIO, ACK, Client

HOST = sys.argv[1] if len(sys.argv) > 1 else "127.0.0.1"
SECONDS = float(sys.argv[2]) if len(sys.argv) > 2 else 5.0
WAV = sys.argv[3] if len(sys.argv) > 3 else None

client = Client(HOST, "python-test")
packets = lost = frames = 0
peak = 0
rate = None
expected = None
pcm = bytearray()
start = time.time()
first_audio = None
paired_after = None

while time.time() - start < SECONDS:
    client.tick()
    got = client.receive()
    if got is None:
        continue
    now = time.time()
    kind, body, addr = got
    if kind == ACK and paired_after is None:
        paired_after = now - start
        print(f"paired with {client.mac_name!r} at {addr[0]}:{addr[1]} after {paired_after:.2f}s, "
              f"streaming={'yes' if client.flags & 1 else 'paused'}")
    elif kind == AUDIO:
        seq, sr, ch, bits, n = struct.unpack_from("<IIBBH", body, 0)
        if first_audio is None:
            first_audio = now - start
        rate = sr
        if expected is not None and seq != expected:
            lost += (seq - expected) & 0xFFFFFFFF
        expected = (seq + 1) & 0xFFFFFFFF
        packets += 1
        frames += n
        samples = struct.unpack_from(f"<{n * 2}h", body, 12)
        peak = max(peak, max(abs(s) for s in samples))
        pcm += body[12:12 + n * 4]

client.close()
if paired_after is None:
    print("NOT PAIRED: the Mac didn't accept the pairing code (or isn't running)")
elapsed = SECONDS - (first_audio or 0)
print(f"audio packets={packets} lost={lost} frames={frames} rate={rate} "
      f"first_audio_after={first_audio if first_audio is None else round(first_audio, 2)}s "
      f"frames/s={frames / elapsed if elapsed > 0 else 0:.0f} peak={peak} ({'SILENT' if peak == 0 else 'has signal'})")
if WAV and rate:
    with wave.open(WAV, "wb") as w:
        w.setnchannels(2)
        w.setsampwidth(2)
        w.setframerate(rate)
        w.writeframes(bytes(pcm))
    print(f"wrote {WAV}")
