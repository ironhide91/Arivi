#!/usr/bin/env python3
"""Reference encoder for the peer wire protocol, written from the BEP text alone.

It shares no code with Arivi. The Rust tests check that Arivi encodes the same bytes and decodes
them back. Run: python3 tools/gen_wire_vectors.py > crates/arivi-protocol/tests/fixtures/wire_vectors.txt
"""
import struct

def msg(mid, payload=b""):
    return struct.pack(">IB", 1 + len(payload), mid) + payload

def u32(n):
    return struct.pack(">I", n)

PSTR = b"BitTorrent protocol"
lines = []

def vec(kind, args, data):
    lines.append(f"{kind}|{args}|{data.hex()}")

# BEP 3 handshake: pstrlen, pstr, 8 reserved bytes, info hash, peer id
def handshake(reserved, info_hash, peer_id):
    return bytes([len(PSTR)]) + PSTR + reserved + info_hash + peer_id

ih = bytes(range(1, 21))
pid = b"-AR0100-abcdefghijkl"
vec("handshake", f"0000000000000000 {ih.hex()} {pid.hex()}", handshake(bytes(8), ih, pid))
# BEP 10 extension bit is 0x10 of byte 5, BEP 5 DHT is 0x01 and BEP 6 fast is 0x04 of byte 7
vec("handshake", f"0000000000100005 {ih.hex()} {pid.hex()}", handshake(bytes([0, 0, 0, 0, 0, 0x10, 0, 0x05]), ih, pid))
vec("handshake", f"0000000000000010 {ih.hex()} {pid.hex()}", handshake(bytes([0, 0, 0, 0, 0, 0, 0, 0x10]), ih, pid))

vec("keepalive", "", struct.pack(">I", 0))
vec("choke", "", msg(0))
vec("unchoke", "", msg(1))
vec("interested", "", msg(2))
vec("notinterested", "", msg(3))
vec("have", "5", msg(4, u32(5)))
vec("have", "4294967295", msg(4, u32(0xFFFFFFFF)))
vec("bitfield", "a5ff", msg(5, bytes.fromhex("a5ff")))
vec("bitfield", "", msg(5))
vec("request", "1 16384 16384", msg(6, u32(1) + u32(16384) + u32(16384)))
vec("piece", f"1 0 {b'hello'.hex()}", msg(7, u32(1) + u32(0) + b"hello"))
vec("piece", "2 32768 ", msg(7, u32(2) + u32(32768)))
vec("cancel", "1 16384 16384", msg(8, u32(1) + u32(16384) + u32(16384)))
vec("port", "6881", msg(9, struct.pack(">H", 6881)))
# BEP 6 fast extension: ids 0x0d to 0x11
vec("suggest", "4", msg(0x0D, u32(4)))
vec("haveall", "", msg(0x0E))
vec("havenone", "", msg(0x0F))
vec("reject", "3 0 16384", msg(0x10, u32(3) + u32(0) + u32(16384)))
vec("allowedfast", "9", msg(0x11, u32(9)))
# BEP 10 extended message: id 20, then the extension's own id
vec("extended", f"0 {b'd1:md6:ut_pexi1eee'.hex()}", msg(20, bytes([0]) + b"d1:md6:ut_pexi1eee"))
vec("extended", "3 ", msg(20, bytes([3])))
vec("unknown", f"99 {b'??'.hex()}", msg(99, b"??"))

# A stream is the concatenation of messages; the Rust test decodes it into the same list.
stream = [l for l in lines if l.split("|")[0] not in ("handshake",)]
vec("stream", str(len(stream)), b"".join(bytes.fromhex(l.split("|")[2]) for l in stream))

print("\n".join(lines))
