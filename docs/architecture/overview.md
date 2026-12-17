# Arivi architecture study

Reference: libtorrent `RC_2_1`, commit `29f4901b1be2` (2026-12-17). Status: **proposed, awaiting review**.

## 1. How libtorrent is put together

| Layer | Main files | Role |
|---|---|---|
| Public API | `session.cpp`, `session_handle.cpp`, `torrent_handle.cpp`, `alert*.cpp` | Handles post calls to the network thread; results come back as alerts |
| Session | `session_impl.cpp` | Owns torrents, sockets, settings, limits |
| Torrent | `torrent.cpp` (13k lines), `peer_list.cpp`, `tracker_list.cpp` | Lifecycle, peer candidates, announces |
| Peer | `peer_connection.cpp`, `bt_peer_connection.cpp` | General peer logic, then the BitTorrent wire format |
| Scheduling | `piece_picker.cpp`, `request_blocks.cpp`, `choker.cpp`, `bandwidth_manager.cpp` | What to request, whom to unchoke, rate limits |
| Disk | `disk_interface.hpp`, `pread_disk_io.cpp`, `pread_storage.cpp`, `disk_cache.cpp`, `part_file.cpp` | Async job interface, thread pools, cache |
| Formats | `bdecode.cpp`, `torrent_info.cpp`, `magnet_uri.cpp` | Metadata |
| Extras | `kademlia/`, `utp_stream.cpp`, `ut_metadata.cpp`, `ut_pex.cpp`, `lsd.cpp`, `upnp.cpp` | DHT, uTP, extensions, discovery, port mapping |

Key idea: **one network thread** runs session, torrent and peer logic, so that state needs no locks. Blocking disk work goes to thread pools (generic and hash jobs are separate) and completions are posted back. In this branch the default disk backend is `pread`, not `mmap`, wherever pread is available.

## 2. Subsystem mapping

| libtorrent | Arivi |
|---|---|
| `bdecode`, `bencoder`, `entry` | `arivi-bencode` |
| `torrent_info`, `info_hash`, `file_storage` (layout model), `units` | `arivi-core` |
| wire codec in `bt_peer_connection`, trackers, `kademlia/`, `magnet_uri`, extensions | `arivi-protocol` |
| `disk_interface`, `pread_*`, `part_file`, hashing | `arivi-storage` |
| `session_impl`, `torrent`, `peer_connection` logic, picker, choker, bandwidth, alerts | `arivi-engine` |
| example `client_test`, UI | root `arivi` package |

libtorrent's `torrent` class does many jobs. Arivi splits it: a torrent task that owns state, plus plain modules (picker, choker, tracker tiers) that take `&mut` state and do no I/O, so they are testable without a network.

## 3. Workspace, single binary, dependencies

One root package `arivi` with the only binary; five library crates statically linked into it.

```mermaid
graph TD
  app[arivi: CLI, config, GPUI] --> engine[arivi-engine]
  engine --> protocol[arivi-protocol]
  engine --> storage[arivi-storage]
  engine --> core[arivi-core]
  protocol --> core
  protocol --> bencode[arivi-bencode]
  storage --> core
  core --> bencode
```

The engine re-exports what the app needs, so the app depends on the engine only. Modules inside crates are created by the milestone that implements them. Crate benchmarks go in each crate's `benches/`; the root `benches/` is for end-to-end ones.

## 4. Module responsibilities

| Crate | Modules | Must not |
|---|---|---|
| bencode | value, parser, decoder, encoder, error | know about torrents |
| core | torrent, metadata, piece, peer, info_hash, types | do I/O |
| protocol | wire, tracker, dht, magnet, extension | touch disk or UI |
| storage | file_storage, piece_storage, disk_io, hash_check | touch the network |
| engine | session, torrent_handle, peer_manager, piece_picker, scheduler, bandwidth, alert | know GPUI exists |
| app | app, cli, config, gui | parse protocol bytes |

## 5. BitTorrent v1 roadmap

1. Bencode, keeping the exact byte span of `info` (hash original bytes, never a re-encoding).
2. Metadata and magnet, with path sanitising from the first day.
3. Storage: piece-to-file mapping, pad files, verification.
4. Wire codec and peer state machine (pure, no sockets).
5. HTTP and UDP trackers.
6. TCP peers with Tokio.
7. Picker: rarest first, priorities, 16 KiB blocks, endgame. First full download.
8. Seeding and choking.
9. DHT, PEX, metadata exchange over BEP 10, local discovery.
10. Session API, resume data, limits. 11. GPUI. 12. v2, uTP, encryption, port mapping.

Milestones 4-7 aim at a thin end-to-end download, using a small engine loop that Milestone 10 hardens.

## 6. BitTorrent v2 roadmap

Decided now so v2 is not a rewrite:

- `InfoHash` has v1, v2 and hybrid cases; never a bare `[u8; 20]`.
- File entries can carry pad and root-hash information; piece and block indices are newtypes.
- Verification goes through one interface, so "compare one SHA-1" is not assumed everywhere.

Later: `file tree` and `piece layers`; per-file SHA-256 Merkle trees over 16 KiB leaves; hash request, hashes and hash reject messages; truncated v2 hash on trackers and DHT; hybrid consistency checks. Study `merkle_tree.cpp` and `hash_picker.cpp`.

## 7. Tokio concurrency

Ownership replaces the single network thread: each piece of mutable state has one owning task.

```mermaid
graph LR
  UI[GPUI or CLI] -- commands --> S[session task]
  S --> T[torrent task: picker, peer table]
  T <--> P[peer tasks]
  P -- block data --> D[disk and hash threads]
  D -- completions --> T
  T -- watch snapshots --> UI
```

- Commands: bounded `mpsc` with a `oneshot` reply. `TorrentHandle` is a cheap clonable sender.
- A torrent task **never awaits a send to a peer** (`try_send`; a persistently full peer is dropped). Two tasks awaiting each other's full queues deadlock.
- Disk back-pressure: a `Semaphore` counts buffered bytes; a peer takes permits before reading a block, so a slow disk slows the sockets (compare `disk_observer`).
- Piece payloads move as `Bytes`: reference counted, not copied.
- Disk jobs use dedicated threads with positional I/O and a separate bounded hashing pool. `spawn_blocking`'s large default limit is no back-pressure.
- Shutdown: stop accepting, signal cancellation, announce `stopped` with a deadline, flush disk, save resume data, join tasks.

## 8. GPUI integration

- GPUI owns the main thread and has its own executor. The Tokio runtime is built by hand on other threads (no `#[tokio::main]`).
- The sides share only channels. `tokio::sync` receivers can be awaited from GPUI tasks; Tokio timers and sockets cannot.
- The engine publishes immutable snapshots on a `watch` channel. A bridge task updates entities a few times per second and calls `cx.notify()` only on what changed.
- Events are bounded and may be dropped, so no state depends on seeing every event.
- A default-on `gui` feature (added at Milestone 11) lets CI and servers build headless. Still one binary.

## 9. Safe Rust

- `#![forbid(unsafe_code)]` in each crate root, the same workspace lint (covers tests and benches), and `tests/safety.rs`.
- No `mmap` (file mapping is unsafe): `std` positional I/O, matching libtorrent's pread backend.
- Peers and pieces are linked by IDs and indices, not pointer cycles.
- Socket options through safe APIs such as `socket2`.
- Dependencies may contain unsafe code: `cargo deny` and `cargo audit` in CI, `cargo geiger` for information.
- `forbid` does not fully police code generated by external macros. A probe with `inventory::submit!` (used by GPUI actions) compiles under it; GPUI itself is still to be checked.

## 10. Testing and interoperability

Unit tests per module; Proptest for round trips and offset mapping; cargo-fuzz for every parser (it needs nightly, so it is a separate developer job, outside the stable build); Criterion with saved baselines.
Interoperability: build libtorrent from the pinned commit and run its example client and seeder with a local tracker on loopback, with DHT, local discovery and port mapping off. Cases: parse its torrents, download, upload, kill a peer mid-transfer, corrupt a piece.

## 11. Build and distribution

`cargo build --release` produces `arivi`. One executable still needs system libraries:

- Linux: windowing, font and GPU driver libraries for GPUI. Build on the oldest supported distribution.
- Windows: MSVC toolchain.
- macOS: a `.app` bundle around the same binary; signing and notarisation to distribute.

## 12. Assumptions

Targets are Linux, Windows and macOS. `gpui` 0.3.0 from crates.io (released 2026-12-09, pre-1.0, expect breaking changes) with `gpui_platform`. Its optional git patches are not applied unless a bug requires one.
