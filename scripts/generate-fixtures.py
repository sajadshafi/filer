#!/usr/bin/env python3
"""Generates tests/protocol-fixtures/*.json, consumed unchanged by the .NET and Swift test suites.

This is deliberately an independent, standard-library-only implementation of the wire format in
docs/03-protocol/WIRE-FORMAT.md. Do not generate fixtures from either product implementation.
Output is deterministic; CI fails if regenerating changes a file.
"""
import base64
import hashlib
import hmac
import json
import pathlib
import struct
import uuid

OUT = pathlib.Path(__file__).resolve().parent.parent / "tests" / "protocol-fixtures"
CONTROL, DATA, PING, ERROR = 1, 2, 3, 4
MIB = 1024 * 1024
TID = "0f8fad5b-d9cb-469f-a165-70867728950e"
SID = "7c9e6679-7425-40de-944b-e07fc1f90ae7"


def b64(raw):
    return base64.b64encode(raw).decode()


def header(kind, length, magic=b"FWP1", flags=0, reserved=0):
    return magic + struct.pack(">BBHI", kind, flags, reserved, length)


# --- P-256 with RFC 6979 deterministic signatures. Test vectors only; not constant time. ---
P = 0xFFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF
N = 0xFFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551
G = (0x6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296,
     0x4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5)


def add(a, b):
    if a is None:
        return b
    if b is None:
        return a
    if a[0] == b[0] and (a[1] + b[1]) % P == 0:
        return None
    m = ((3 * a[0] * a[0] - 3) * pow(2 * a[1], -1, P) if a == b
         else (b[1] - a[1]) * pow(b[0] - a[0], -1, P)) % P
    x = (m * m - a[0] - b[0]) % P
    return x, (m * (a[0] - x) - a[1]) % P


def mul(k, point):
    result = None
    while k:
        if k & 1:
            result = add(result, point)
        point = add(point, point)
        k >>= 1
    return result


def sign(d, message):
    h = hashlib.sha256(message).digest()
    z = int.from_bytes(h, "big")
    seed = d.to_bytes(32, "big") + (z % N).to_bytes(32, "big")
    v, k = b"\x01" * 32, b"\x00" * 32
    for sep in (b"\x00", b"\x01"):
        k = hmac.digest(k, v + sep + seed, "sha256")
        v = hmac.digest(k, v, "sha256")
    v = hmac.digest(k, v, "sha256")
    nonce = int.from_bytes(v, "big")
    r = mul(nonce, G)[0] % N
    s = pow(nonce, -1, N) * (z + r * d) % N
    return r.to_bytes(32, "big") + s.to_bytes(32, "big")


def frames():
    ping, hello = header(PING, 0), b'{"v":1,"type":"pause"}'
    data = uuid.UUID(TID).bytes + struct.pack(">IIQ", 7, 2, 524288) + b"filer"
    valid = [
        ("ping", PING, ping, b""),
        ("control", CONTROL, header(CONTROL, len(hello)) + hello, hello),
        ("data", DATA, header(DATA, len(data)) + data, data),
        ("error", ERROR, header(ERROR, 2) + b"{}", b"{}"),
    ]
    header_only = [
        ("max control", CONTROL, MIB, True), ("control too large", CONTROL, MIB + 1, False),
        ("control too small", CONTROL, 1, False), ("max data", DATA, MIB + 32, True),
        ("data too large", DATA, MIB + 33, False), ("data without file bytes", DATA, 32, False),
        ("ping with payload", PING, 1, False), ("type zero", 0, 2, False), ("type five", 5, 2, False),
        ("length high bit", CONTROL, 0x80000002, False), ("length all ones", CONTROL, 0xFFFFFFFF, False),
    ]
    headers = [dict(name=n, hex=header(t, l).hex(), type=t, length=l, valid=ok) for n, t, l, ok in header_only]
    headers += [
        dict(name="bad magic", hex=header(PING, 0, magic=b"FWP2").hex(), valid=False),
        dict(name="tls record instead of frame", hex="160301020001000001fc0303", valid=False),
        dict(name="flags set", hex=header(PING, 0, flags=1).hex(), valid=False),
        dict(name="reserved set", hex=header(PING, 0, reserved=1).hex(), valid=False),
    ]
    return dict(
        frames=[dict(name=n, type=t, hex=raw.hex(), payloadHex=p.hex()) for n, t, raw, p in valid],
        headers=headers,
        dataHeader=dict(payloadHex=data.hex(), transferId=TID, fileId=7, chunkIndex=2, offset=524288,
                        bytesHex=b"filer".hex()))


def messages():
    n, d = b64(bytes(range(32))), b64(hashlib.sha256(b"abc").digest())
    key, sig = b64(b"\x04" + bytes(64)), b64(bytes(64))
    entry = dict(id=1, path="a.txt", kind="file", size=3)
    manifest = dict(chunkSize=262144, entries=[entry])
    good = {
        "hello": dict(versions=[1], deviceName="iPhone", nonce=n, maxChunkSize=1048576),
        "hello_ack": dict(version=1, deviceName="Desktop", nonce=n, maxChunkSize=1048576, pairingSessionId=SID),
        "pair_request": dict(mode="token", publicKey=key, signature=sig, sessionId=SID, proof=d),
        "pair_accepted": dict(remembered=True, proof=d),
        "transfer_offer": dict(transferId=TID, manifest=manifest),
        "transfer_accept": dict(transferId=TID, skippedFileIds=[2]),
        "file_begin": dict(transferId=TID, fileId=1),
        "file_chunk_ack": dict(transferId=TID, fileId=1, chunkIndex=0),
        "file_end": dict(transferId=TID, fileId=1, size=3, sha256=d),
        "file_verified": dict(transferId=TID, fileId=1, sha256=d),
        "transfer_complete": dict(transferId=TID),
        "cancel": dict(transferId=TID, fileId=1, reason="cancelled"),
        "pause": dict(transferId=TID),
        "resume_request": dict(transferId=TID),
        "error": dict(code="insufficient_storage", message="Disk full", transferId=TID, fileId=1),
    }
    full = {k: dict(v=1, type=k, **v) for k, v in good.items()}
    cases = []

    def case(name, body, valid, error=None, frame=None):
        text = body if isinstance(body, str) else json.dumps(body, separators=(",", ":"), ensure_ascii=False)
        frame = frame or (ERROR if '"type":"error"' in text else CONTROL)
        cases.append(dict(name=name, frameType=frame, json=text, valid=valid, **(dict(error=error) if error else {})))

    for name, body in full.items():
        case(name, body, True)
    bad = "protocol_error"
    case("credential mode", dict(v=1, type="pair_request", mode="credential", publicKey=key, signature=sig), True)
    case("connection-scoped error", dict(v=1, type="error", code="timeout"), True)
    case("unknown optional field ignored", {**full["pause"], "future": {"x": [1]}}, True)
    case("uppercase uuid accepted", {**full["pause"], "transferId": TID.upper()}, True)
    case("future version", {**full["pause"], "v": 2}, False, "unsupported_version")
    case("missing version", dict(type="pause", transferId=TID), False, bad)
    case("string version", {**full["pause"], "v": "1"}, False, bad)
    case("unknown type", {**full["pause"], "type": "format_disk"}, False, bad)
    case("numeric type", {**full["pause"], "type": 1}, False, bad)
    case("missing field", dict(v=1, type="pause"), False, bad)
    case("null field", dict(v=1, type="pause", transferId=None), False, bad)
    case("bad uuid", {**full["pause"], "transferId": "nope"}, False, bad)
    case("array root", "[]", False, bad)
    case("truncated json", '{"v":1,"type":"pause"', False, bad)
    case("trailing garbage", json.dumps(full["pause"]) + "x", False, bad)
    case("short nonce", {**full["hello"], "nonce": b64(b"x")}, False, bad)
    case("invalid base64", {**full["hello"], "nonce": "!!!!"}, False, bad)
    case("no versions", {**full["hello"], "versions": []}, False, bad)
    case("empty device name", {**full["hello"], "deviceName": ""}, False, bad)
    case("long device name", {**full["hello"], "deviceName": "x" * 65}, False, bad)
    case("control character in device name", {**full["hello"], "deviceName": "a\nb"}, False, bad)
    case("chunk size too small", {**full["hello"], "maxChunkSize": 1}, False, bad)
    case("token mode without proof",
         {k: v for k, v in full["pair_request"].items() if k != "proof"}, False, bad)
    case("credential mode with proof", {**full["pair_request"], "mode": "credential"}, False, bad)
    case("negative file id", {**full["file_begin"], "fileId": -1}, False, bad)
    case("file id over 32 bits", {**full["file_begin"], "fileId": 2 ** 32}, False, bad)
    case("fractional file id", {**full["file_begin"], "fileId": 1.5}, False, bad)
    case("negative size", {**full["file_end"], "size": -1}, False, bad)
    case("size over 2^53-1", {**full["file_end"], "size": 2 ** 53}, False, bad)
    case("short digest", {**full["file_end"], "sha256": b64(b"x")}, False, bad)
    case("unknown cancel reason", {**full["cancel"], "reason": "bored"}, False, bad)
    case("unknown error code", dict(v=1, type="error", code="boom"), False, bad)
    case("file error without transfer", dict(v=1, type="error", code="timeout", fileId=1), False, bad)
    case("error in control frame", full["error"], False, bad, frame=CONTROL)
    case("control in error frame", full["pause"], False, bad, frame=ERROR)
    return dict(cases=cases)


def paths():
    ok = ["a.txt", "Photos/2026/IMG_0001.HEIC", "\u00e9t\u00e9.txt", "\u65e5\u672c\u8a9e/\u5199\u771f.jpg",
          "\U0001F600.png", ".hidden", "a..b", "COM10.txt", "console.log", "with space.txt",
          "x" * 255, "/".join(["d"] * 32)]
    unsafe = ["", "/etc/passwd", "../a", "a/../b", "a/..", "./a", "a//b", "a/", "C:/a", "C:a", "a\\b", "\\\\srv\\share",
              "a:stream", "a*", "a?", 'a"', "a<", "a>", "a|", "a\u0000", "a\nb", "a\u007f", "a\u0085", "a.", "a ", "a./b",
              "CON", "nul.txt", "Aux", "COM1", "lpt9.log", "COM\u00b9", "dir/PRN.x", "CONIN$", "NUL .txt",
              "e\u0301.txt", "x\u202egpj.exe", "x\u2066y", "a\uffff", "a\ufdd0", "x" * 256, "\u00e9" * 128, "/".join(["d"] * 33),
              "/".join(["x" * 200] * 6)]
    return dict(valid=ok, unsafe=unsafe)


def manifests():
    def f(i, path, size=1, **extra):
        return dict(id=i, path=path, kind="file", size=size, **extra)

    def d(i, path, size=0):
        return dict(id=i, path=path, kind="directory", size=size)

    def m(*entries, chunk=262144):
        return dict(chunkSize=chunk, entries=list(entries))

    bad = "invalid_manifest"
    rows = [
        ("single file", m(f(1, "a")), None), ("empty file", m(f(1, "a", 0)), None),
        ("nested", m(d(1, "p"), f(2, "p/a"), f(3, "p/q/b", modifiedAt=1700000000000)), None),
        ("empty directory", m(d(1, "p")), None), ("max file size", m(f(1, "a", 2 ** 53 - 1)), None),
        ("no entries", m(), bad), ("duplicate id", m(f(1, "a"), f(1, "b")), bad),
        ("duplicate path", m(f(1, "a"), f(2, "a")), bad), ("case collision", m(f(1, "a"), f(2, "A")), bad),
        ("non-ascii case collision", m(f(1, "\u00e9"), f(2, "\u00c9")), bad),
        ("file is implied directory", m(f(1, "a"), f(2, "a/b")), bad),
        ("file is declared directory", m(d(1, "a"), f(2, "a")), bad),
        ("directory case collision", m(f(1, "p/a"), f(2, "P/b")), bad),
        ("symlink kind", m(dict(id=1, path="a", kind="symlink", size=0)), bad),
        ("negative size", m(f(1, "a", -1)), bad), ("directory with size", m(d(1, "a", 1)), bad),
        ("total overflow", m(f(1, "a", 2 ** 53 - 1), f(2, "b", 1)), bad),
        ("chunk too small", m(f(1, "a"), chunk=65535), bad), ("chunk too large", m(f(1, "a"), chunk=MIB + 1), bad),
        ("traversal", m(f(1, "../a")), "unsafe_path"),
        ("negative time", m(f(1, "a", modifiedAt=-1)), bad),
    ]
    return dict(cases=[dict(name=n, manifest=x, **(dict(error=e) if e else {})) for n, x, e in rows])


def pairing():
    secret = "0123456789ABCDEFGHJK"
    d = int.from_bytes(hashlib.sha256(b"filer fixture client key").digest(), "big") % N
    x, y = mul(d, G)
    public = b"\x04" + x.to_bytes(32, "big") + y.to_bytes(32, "big")
    spki = bytes.fromhex("3059301306072A8648CE3D020106082A8648CE3D030107034200") + public
    server_fp = hashlib.sha256(b"fixture server spki").digest()
    client_nonce, server_nonce = bytes(range(32)), bytes(range(32, 64))
    tail = server_fp + client_nonce + server_nonce + hashlib.sha256(spki).digest()
    session = uuid.UUID(SID).bytes

    def proof(label):
        return hmac.digest(secret.encode(), label + b"\0" + session + tail, "sha256").hex()

    signed = b"FWP1 auth client\0" + tail
    uri = (f"filer://pair?v=1&h=192.168.1.20&h=10.0.0.5&p=49320&s={session.hex()}&t={secret}"
           f"&f={server_fp.hex()}&e=1800000000")
    return dict(
        secret=secret, typedSecrets=["01234-56789-ABCDE-FGHJK", "o1234 56789 abcde fghjk", "0l234-56789-abcde-fghjk"],
        invalidSecrets=["", "01234", "01234-56789-ABCDE-FGHJU", "01234-56789-ABCDE-FGHJKK"],
        sessionId=SID, serverFingerprintHex=server_fp.hex(), clientNonceHex=client_nonce.hex(),
        serverNonceHex=server_nonce.hex(), clientPrivateKeyHex=d.to_bytes(32, "big").hex(),
        clientPublicKeyHex=public.hex(), clientFingerprintHex=hashlib.sha256(spki).hexdigest(),
        clientProofHex=proof(b"FWP1 pair client"), serverProofHex=proof(b"FWP1 pair server"),
        signedBytesHex=signed.hex(), signatureHex=sign(d, signed).hex(),
        uri=dict(text=uri, hosts=["192.168.1.20", "10.0.0.5"], port=49320, expiresAt=1800000000),
        invalidUris=["", "https://example.com", uri.replace("v=1", "v=2"), uri.replace("p=49320", "p=0"),
                     uri.replace("p=49320", "p=70000"), uri + "&p=1", uri.replace("&f=", "&g="), uri[:-20]])


if __name__ == "__main__":
    OUT.mkdir(parents=True, exist_ok=True)
    for build in (frames, messages, paths, manifests, pairing):
        text = json.dumps(build(), indent=2, ensure_ascii=True) + "\n"
        (OUT / f"{build.__name__}.json").write_text(text, encoding="utf-8", newline="\n")
