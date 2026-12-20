# Milestone 4: wire protocol (awaiting review)

Done: `arivi-protocol::wire` (peer ids, two-stage handshake, message codec, allowed-fast set, `PeerSession` state machine), `Bitfield` and `BlockRequest` in `arivi-core`, a wire fuzz target, and removal of a cargo-lints table from Milestone 3 that made the pinned Rust 1.97.1 print a warning on every command.

## Evidence

| Check | Result |
|---|---|
| Independent reference | `tools/gen_wire_vectors.py`, written from the BEPs with no shared code: all 22 message kinds, a combined stream and 3 handshakes match byte for byte, encoding and decoding |
| BEP 6 worked example | the allowed-fast set for 1313 pieces matches the BEP's numbers, for 7 and 9 pieces |
| Tests | 43 unit tests in arivi-protocol (wire and magnet, 21 of them for the session), 7 property tests, 3 vector tests, 1 allocation test |
| Fragmentation | property test: any cut points, and byte by byte, give the same messages |
| State machine | property test: random messages and actions (120 steps) never break the invariants, with default and tiny limits |
| AddressSanitizer + LeakSanitizer fuzzing | 1,181,803 runs; the fuzz body asserts fragmentation-independence, encode/decode identity and session invariants; no findings |
| MemorySanitizer replay | 591 grown-corpus inputs; no findings |
| Allocations, steady state | decode (control messages and 16 KiB blocks), encode into a reused buffer, serve and receive cycle: 0 each (asserted); a read buffer allocates once when first split |

## Performance (single-CPU container, data in cache)

| | |
|---|---|
| Decode small messages (have, request, choke) | 36 ns each, 28 million per second |
| Decode a 16 KiB block (zero-copy) | about 0.7 µs including copying it into the buffer |
| Encode a request / a 16 KiB block into a reused buffer | 8 ns / 104 ns |
| Handshake encode / decode | 2.8 ns / 4.8 ns |
| Allowed-fast set (5 pieces) | 89 ns |
| Session: serve a request, send a request, receive its block | 90 ns |

The protocol layer is far from a bottleneck. A gigabit connection carries about 7,600 blocks a second.

## Open

- Not exercised against a real peer yet; libtorrent interoperability starts in Milestones 6 and 8.
- No fuzz coverage of the extension payloads (Milestone 9).
