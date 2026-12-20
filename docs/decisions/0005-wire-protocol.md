# ADR 0005: the peer wire protocol

**Pure layers, no sockets.** `Codec` (bytes to messages and back), the handshake functions and `PeerSession` (connection state) do no I/O, so they are tested exhaustively, fuzzed and benchmarked without a network. Milestone 6 only adds the read and write loops around them.
**Zero-copy payloads.** Decoded `piece` and `bitfield` payloads are `Bytes` slices of the read buffer, with no copy; `piece_header` lets a sender write a block read from disk without copying it into a message buffer. Cost: a retained block keeps its whole read buffer alive, so blocks must go to disk promptly.
**Framing.** Messages over 1 MiB are refused (libtorrent's limit) before any buffering. Each known message has its exact length checked; a wrong size is fatal because the stream cannot be trusted afterwards.
**Unknown ids pass through** as `Message::Unknown` and are ignored by the session, so new messages (BEP 52's hash messages) do not break a connection.
**Handshake in two stages.** The first 48 bytes give the info hash, so a server can choose the torrent and answer before the peer id arrives. Garbage is refused after one byte.
**What ends a connection** (`ProtocolError`): a Fast Extension or extension message that was not negotiated, a piece number out of range, a bitfield of the wrong size, and too many invalid requests. **What does not:** a request while choked (it may have crossed our `choke`), a duplicate, a full queue, a late or unrequested block: refused or ignored. Out-of-range or zero-length requests are refused and counted, and the peer is dropped after 50. Spare bits in a bitfield are forgiven, as libtorrent does.
**Choke semantics.** Without the Fast Extension a choke voids all requests in flight; with it they stay until served or rejected, and our own choke sends `reject request` for every waiting request that is not allowed-fast.
**Allowed-fast set.** BEP 6's algorithm, verified against the BEP's own example. IPv4 is masked to its /24 as the BEP says; libtorrent hashes the whole address. The set is sent explicitly, so peers need not agree on the algorithm. IPv6 uses the whole address in both.
**Limits per peer:** 500 requests each way, blocks up to 128 KiB, 64 remembered allowed-fast pieces: bounded memory against a hostile peer.

**Not covered.** Encrypted connections (MSE), the content of the extension handshake (Milestone 9), hash messages (Milestone 12), sessions before metadata is known for magnet links (Milestone 9), and checking that a block lies inside its piece (the caller knows piece sizes; the session only knows the piece count).
**Randomness** for peer ids is supplied by the caller; no random-number dependency yet.
