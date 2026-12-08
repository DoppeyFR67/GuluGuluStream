#!/usr/bin/env python3
"""Pretends to be the Windows receiver's microphone: pairs with the Mac app and, whenever the Mac asks
for the mic (flag 0x02), sends a 440 Hz tone as mic packets (48 kHz mono). Plays nothing itself, but an
app recording "PC Microphone" on the Mac will hear the tone.
Usage: python3 tools/fake_pc_mic.py [host] [seconds]
Pairing code: GULUGULUSTREAM_CODE, or (on the sending Mac) read from the app's settings. See astr_client.py.
"""
import math
import struct
import sys
import time

from astr_client import ACK, MIC, Client, header

HOST = sys.argv[1] if len(sys.argv) > 1 else "127.0.0.1"
SECONDS = float(sys.argv[2]) if len(sys.argv) > 2 else 15
RATE, FRAMES = 48000, 480

client = Client(HOST, "fake-pc-mic")
client.sock.settimeout(0.002)   # keep the 10 ms mic packets on time
start = time.time()
next_packet = time.time()
mic_wanted = False
seq = phase = sent = 0
while time.time() - start < SECONDS:
    client.tick()
    got = client.receive()
    now = time.time()
    if got and got[0] == ACK:
        wanted = bool(client.flags & 0x02)
        if wanted != mic_wanted:
            print(f"{now - start:5.1f}s mic wanted: {wanted}", flush=True)
        mic_wanted = wanted
    if mic_wanted and client.paired and now >= next_packet:
        samples = []
        for _ in range(FRAMES):
            samples.append(int(0.3 * 32767 * math.sin(2 * math.pi * 440 * phase / RATE)))
            phase += 1
        client.send(header(MIC) + struct.pack("<IIBBH", seq, RATE, 1, 16, FRAMES)
                    + struct.pack(f"<{FRAMES}h", *samples))
        seq += 1
        sent += 1
        next_packet += FRAMES / RATE
        if now - next_packet > 0.1:
            next_packet = now
    elif not mic_wanted:
        next_packet = now
client.close()
print(f"paired: {client.paired}, sent {sent} mic packets")
