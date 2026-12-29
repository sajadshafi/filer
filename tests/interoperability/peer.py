#!/usr/bin/env python3
"""A standard-library FWP client that shares no code with either product. It stands in for a phone.

  peer.py <pairing-uri-file> --send FILE --receive-dir DIR   pair, send FILE, accept one transfer, verify both
  peer.py --typed HOST PORT CODE --send FILE                 the same with the typed code, no known key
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
WINDOW, MAX_UNVERIFIED = 16, 32
SPKI_PREFIX = bytes.fromhex("3059301306072A8648CE3D020106082A8648CE3D030107034200")


class Peer:
    def __init__(self, q):
        pin = q.get("f", [None])[0]
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        context.minimum_version = ssl.TLSVersion.TLSv1_3
        context.set_alpn_protocols(["fwp/1"])
        # The key is self-signed by design. Trust comes from the pin check below, before anything is sent.
        context.check_hostname, context.verify_mode = False, ssl.CERT_NONE
        self.tls = context.wrap_socket(socket.create_connection((q["h"][0], int(q["p"][0])), 5))
        certificate = self.tls.getpeercert(binary_form=True)
        start = certificate.index(SPKI_PREFIX)
        fingerprint = hashlib.sha256(certificate[start:start + 91]).digest()
        # Without a pin, pair() authenticates the key: the server proof covers this fingerprint.
        if pin and fingerprint.hex() != pin:
            raise SystemExit("server key does not match the pairing code")
        print(f"TLS {self.tls.version()} {self.tls.cipher()[0]} alpn={self.tls.selected_alpn_protocol()} {'pin ok' if pin else 'not yet trusted'}")
        self.tls.settimeout(90)
        self.pair(q, fingerprint)

    def pair(self, q, fingerprint):
        nonce = secrets.token_bytes(32)
        self.send("hello", versions=[1], deviceName="Python peer", nonce=fx.b64(nonce), maxChunkSize=1048576)
        ack = self.expect("hello_ack")
        d = secrets.randbelow(fx.N - 1) + 1
        x, y = fx.mul(d, fx.G)
        public = b"\x04" + x.to_bytes(32, "big") + y.to_bytes(32, "big")
        tail = fingerprint + nonce + b64decode(ack["nonce"]) + hashlib.sha256(SPKI_PREFIX + public).digest()
        session = uuid.UUID(q["s"][0] if "s" in q else ack["pairingSessionId"])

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


def outgoing_files(peer, transfer, path, count, digests, acknowledged):
    """Sends the files, yielding whenever the window is full so the caller can read replies.

    A peer that never reads would make the desktop queue replies without end, so the desktop drops it."""
    size, chunks = path.stat().st_size, 0
    for number in range(1, count + 1):
        while len(digests) >= MAX_UNVERIFIED:
            yield
        peer.send("file_begin", transferId=transfer, fileId=number)
        whole = hashlib.sha256()
        with path.open("rb") as f:
            for index, data in enumerate(iter(lambda: f.read(CHUNK), b"")):
                while chunks - sum(acknowledged.values()) >= WINDOW:
                    yield
                whole.update(data)
                head = uuid.UUID(transfer).bytes + struct.pack(">IIQ", number, index, index * CHUNK)
                peer.tls.sendall(fx.header(fx.DATA, 32 + len(data)) + head + data)
                chunks += 1
        digests[number] = whole.digest()
        peer.send("file_end", transferId=transfer, fileId=number, size=size, sha256=fx.b64(whole.digest()))


def exchange(peer, path, folder, count=1):
    """Sends files while receiving whatever the desktop offers on the same connection."""
    size, outgoing = path.stat().st_size, str(uuid.uuid4())
    entries = [dict(id=i + 1, path=path.name if count == 1 else f"many/{i:05}-{path.name}", kind="file", size=size)
               for i in range(count)]
    peer.send("transfer_offer", transferId=outgoing, manifest=dict(chunkSize=CHUNK, entries=entries))
    sent, received = False, folder is None
    incoming, files, current, digest = None, {}, None, None
    sending, digests, acknowledged, verified = None, {}, {}, 0
    while not (sent and received):
        m = peer.read()
        if isinstance(m, tuple):
            chunk = struct.unpack(">I", m[0][20:24])[0]
            current.write(m[1])
            digest.update(m[1])
            peer.send("file_chunk_ack", transferId=incoming, fileId=struct.unpack(">I", m[0][16:20])[0], chunkIndex=chunk)
        elif m["type"] == "transfer_accept":
            sending = outgoing_files(peer, outgoing, path, count, digests, acknowledged)
        elif m["type"] == "file_chunk_ack":
            acknowledged[m["fileId"]] = m["chunkIndex"] + 1  # Acknowledgements are cumulative within a file.
        elif m["type"] == "file_verified":
            assert b64decode(m["sha256"]) == digests.pop(m["fileId"]), "digest mismatch"
            verified += 1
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
            assert verified == count, f"only {verified} of {count} files were verified"
            sent = True
            print(f"desktop verified {count} x {size} bytes")
        else:
            raise SystemExit(f"unexpected {m}")
        if sending:
            next(sending, None)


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
    a.add_argument("--typed", nargs=3)
    a.add_argument("--send", type=pathlib.Path)
    a.add_argument("--count", type=int, default=1, help="send the file this many times under different names")
    a.add_argument("--receive-dir", type=pathlib.Path)
    a.add_argument("--mdns", nargs="?", type=int, const=5)
    o = a.parse_args()
    if o.mdns:
        mdns(o.mdns)
    if o.typed:
        query = dict(h=[o.typed[0]], p=[o.typed[1]], t=[o.typed[2].replace("-", "")])
    else:
        query = urllib.parse.parse_qs(urllib.parse.urlsplit(o.uri.read_text()).query)
    exchange(Peer(query), o.send, o.receive_dir, o.count)
