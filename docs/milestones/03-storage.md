# Milestone 3: storage (awaiting review)

Done: `arivi-storage` (platform rules, piece to file mapping, positional I/O, file pool, `Storage`, hash verification, async `DiskIo`), plus `arivi-core` changes: public, case-aware `resolve_conflicts` and `TorrentPath::new`. CI workflow and `.gitattributes` added.

## Evidence

| Check | Result |
|---|---|
| Tests | 26 in storage (blocking, mapping, async, allocations), core now 39; real torrents with real SHA-1 hashes |
| Mapping vs a byte-by-byte model | property test: every byte lands in the right file and offset; padding flagged |
| Piece priorities vs model | property test |
| Case-insensitive renaming | property test: no collisions after folding |
| Concurrency | 8 threads writing at once with only 2 open handles; 100-way concurrent async writes through a 1-slot queue and 1-block budget; no deadlock, no budget leak |
| AddressSanitizer + LeakSanitizer | all storage tests clean (an early run found leaks, all in my own test helper, since fixed) |
| MemorySanitizer, standard library rebuilt | all storage tests clean |
| Allocations, steady state | write, read, verify with reused buffer, mapping: 0 each (asserted); verify with a fresh buffer: 1 |
| Windows | `cargo check` and clippy `-D warnings` pass for `x86_64-pc-windows-gnu`, all targets; not executed |

## Performance (shared single-CPU container, page cache; two runs, so ranges)

| | |
|---|---|
| SHA-1 alone, 4 MiB | 1.5 to 1.7 GiB/s |
| `verify_piece`, 4 MiB | 1.35 to 1.7 GiB/s: 3 to 11% slower than hashing alone |
| 16 KiB write / read, direct | 1.8 to 2.5 µs / 0.9 to 1.1 µs |
| Same write through `DiskIo`, awaited | 6.4 to 9.2 µs: the thread hand-off costs about 5 µs |
| 64 writes in flight through `DiskIo` | about 3.1 µs each |
| Map a request in a 100,000-file torrent | 150 to 190 ns |

These measure Arivi's overhead, not disk hardware. On one CPU the hand-off cost is pessimistic.

## Open

- No `.parts` file for skipped files (ADR 0004); no move-storage or free-space check.
- Real-disk behaviour (large cold files, fsync cost, Windows) is unmeasured.
- Interoperability with libtorrent on real downloads starts with Milestone 8.
