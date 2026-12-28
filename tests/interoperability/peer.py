#!/usr/bin/env python3
"""A standard-library FWP client that shares no code with either product. It stands in for a phone.

  peer.py <pairing-uri-file> --send FILE --receive-dir DIR   pair, send FILE, accept one transfer, verify both
  peer.py --mdns [seconds]                                   look for _filer._tcp on the LAN
"""
import argparse
import hashlib
import hmac
import importlib.util
import json
import os
import pathlib
import secrets
import socket
import ssl
import struct
import time
import urllib.parse
import uuid
from base64 import b64decode, b64encode

HERE = pathlib.Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("fixtures", HERE.parent.parent / "scripts" / "generate-fixtures.py")
fx = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fx)
CHUNK = 262144
SPKI_PREFIX = bytes.fromhex("3059301306072A8648CE3D020106082A8648CE3D030107034200")


class Peer:
    def __init__(self, uri):
        q = urllib.parse.parse_qs(urllib.parse.urlsplit(uri).query)
        pin = q["f"][0]
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        context.minimum_version = ssl.TLSVersion.TLSv1_3
        context.set_alpn_protocols(["fwp/1"])
        # The key is self-signed by design. Trust comes from the pin check below, before anything is sent.
        context.check_hostname, context.verify_mode = False, ssl.CERT_NONE
        self.tls = context.wrap_socket(socket.create_connection((q["h"][0], int(q["p"][0])), 5))
        certificate = self.tls.getpeercert(binary_form=True)
        start = certificate.index(SPKI_PREFIX)
        fingerprint = hashlib.sha256(certificate[start:start + 91]).digest()
        if fingerprint.hex() != pin:
            raise SystemExit("server key does not match the pairing code")
        print(f"TLS {self.tls.version()} {self.tls.cipher()[0]} alpn={self.tls.selected_alpn_protocol()} pin ok")
        self.pair(q, fingerprint)

    def pair(self, q, fingerprint):
        nonce = secrets.token_bytes(32)
        self.send("hello", versions=[1], deviceName="Python peer", nonce=fx.b64(nonce), maxChunkSize=1048576)
        ack = self.expect("hello_ack")
        d = secrets.randbelow(fx.N - 1) + 1
        x, y = fx.mul(d, fx.G)
        public = b"\x04" + x.to_bytes(32, "big") + y.to_bytes(32, "big")
        tail = fingerprint + nonce + b64decode(ack["nonce"]) + hashlib.sha256(SPKI_PREFIX + public).digest()
        session = uuid.UUID(q["s"][0])

        def proof(label):
            return hmac.digest(q["t"][0].encode(), label + b"\0" + session.bytes + tail, "sha256")

        self.send("pair_request", mode="token", publicKey=fx.b64(public), sessionId=str(session),
                  signature=fx.b64(fx.sign(d, b"FWP1 auth client\0" + tail)), proof=fx.b64(proof(b"FWP1 pair client")))
        if b64decode(self.expect("pair_accepted")["proof"]) != proof(b"FWP1 pair server"):
            raise SystemExit("server does not know the pairing secret")
        print(f"paired with {ack['deviceName']}")

    def send(self, kind, **body):
        raw = json.dumps(dict(v=1, type=kind, **body)).encode()
        self.tls.sendall(fx.header(fx.ERROR if kind == "error" else fx.CONTROL, len(raw)) + raw)

    def exactly(self, count):
        data = bytearray()
        while len(data) < count:
            part = self.tls.recv(count - len(data))
            if not part:
                raise SystemExit("connection closed")
            data += part
        return bytes(data)

    def read(self):
        """Returns a control message, or (header, bytes) for data."""
        while True:
            head = self.exactly(12)
            kind, _, _, length = struct.unpack(">BBHI", head[4:])
            payload = self.exactly(length)
            if kind == fx.PING:
                continue
            return (payload[:32], payload[32:]) if kind == fx.DATA else json.loads(payload)

    def expect(self, kind):
        message = self.read()
        if not isinstance(message, dict) or message["type"] != kind:
            raise SystemExit(f"expected {kind}, got {message}")
        return message


def exchange(peer, path, folder):
    """Sends one file while receiving whatever the desktop offers on the same connection."""
    size, outgoing = path.stat().st_size, str(uuid.uuid4())
    entry = dict(id=1, path=path.name, kind="file", size=size)
    peer.send("transfer_offer", transferId=outgoing, manifest=dict(chunkSize=CHUNK, entries=[entry]))
    sent = received = False
    incoming, files, current, digest = None, {}, None, None
    while not (sent and received):
        m = peer.read()
        if isinstance(m, tuple):
            chunk = struct.unpack(">I", m[0][20:24])[0]
            current.write(m[1])
            digest.update(m[1])
            peer.send("file_chunk_ack", transferId=incoming, fileId=struct.unpack(">I", m[0][16:20])[0], chunkIndex=chunk)
        elif m["type"] == "transfer_accept":
            peer.send("file_begin", transferId=outgoing, fileId=1)
            whole = hashlib.sha256()
            with path.open("rb") as f:
                for index, data in enumerate(iter(lambda: f.read(CHUNK), b"")):
                    whole.update(data)
                    head = uuid.UUID(outgoing).bytes + struct.pack(">IIQ", 1, index, index * CHUNK)
                    peer.tls.sendall(fx.header(fx.DATA, 32 + len(data)) + head + data)
            peer.send("file_end", transferId=outgoing, fileId=1, size=size, sha256=fx.b64(whole.digest()))
        elif m["type"] == "file_verified":
            assert b64decode(m["sha256"]) == whole.digest()
        elif m["type"] == "transfer_offer":
            incoming = m["transferId"]
            files = {e["id"]: e for e in m["manifest"]["entries"] if e["kind"] == "file"}
            peer.send("transfer_accept", transferId=incoming, skippedFileIds=[])
        elif m["type"] == "file_begin":
            current, digest = (folder / files[m["fileId"]]["path"].replace("/", "_")).open("wb"), hashlib.sha256()
        elif m["type"] == "file_end":
            current.close()
            assert b64decode(m["sha256"]) == digest.digest(), "digest mismatch"
            peer.send("file_verified", transferId=incoming, fileId=m["fileId"], sha256=m["sha256"])
            del files[m["fileId"]]
            if not files:
                peer.send("transfer_complete", transferId=incoming)
                received = True
                print("received and verified the desktop's files")
        elif m["type"] == "transfer_complete":
            sent = True
            print(f"desktop verified {size} bytes")
        elif m["type"] != "file_chunk_ack":
            raise SystemExit(f"unexpected {m}")


def mdns(seconds):
    question = b"".join(bytes([len(p)]) + p for p in (b"_filer", b"_tcp", b"local")) + b"\0"
    packet = struct.pack(">6H", 0, 0, 1, 0, 0, 0) + question + struct.pack(">HH", 12, 0x8001)
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.settimeout(1)
    found, end = set(), time.time() + seconds
    while time.time() < end and not found:
        s.sendto(packet, ("224.0.0.251", 5353))
        try:
            while True:
                data, sender = s.recvfrom(9000)
                if b"_filer" in data and struct.unpack(">H", data[6:8])[0]:
                    found.add(sender[0])
                    print(f"answer from {sender[0]}: {data!r}")
        except TimeoutError:
            pass
    raise SystemExit(0 if found else "no _filer._tcp answer")


if __name__ == "__main__":
    a = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    a.add_argument("uri", nargs="?", type=pathlib.Path)
    a.add_argument("--send", type=pathlib.Path)
    a.add_argument("--receive-dir", type=pathlib.Path)
    a.add_argument("--mdns", nargs="?", type=int, const=5)
    o = a.parse_args()
    if o.mdns:
        mdns(o.mdns)
    exchange(Peer(o.uri.read_text()), o.send, o.receive_dir)
