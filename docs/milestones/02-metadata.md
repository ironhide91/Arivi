# Milestone 2: torrent metadata and magnet links (awaiting review)

Done: `arivi-core` (types, info hashes, path sanitising, piece geometry, `.torrent` parsing, file priorities) and `arivi-protocol::magnet`.

## Evidence

| Check | Result |
|---|---|
| libtorrent's 112 test torrents | all verdicts recorded; matches libtorrent except the three differences in ADR 0003, plus v2-only |
| libtorrent's expected paths (`slash_path`, duplicates, `invalid_name2`, ...) | identical |
| Info hash, 63 accepted torrents | equal to an independent SHA-1 over the located `info` bytes (a separate Python scanner) |
| Property tests | paths always safe, unique and conflict-free; offsets contiguous; magnet print-then-parse is the identity; no panics |
| Resolver rewrite | tree version equals the simple version on random colliding paths |
| AddressSanitizer + LeakSanitizer fuzzing | torrent: 886,210 runs; magnet: 2,115,793 runs; invariants asserted; no findings |
| MemorySanitizer replay | 600 torrent and 903 magnet inputs; no findings |

## Performance (10,000 files, 709 KB)

| | Allocations | Time |
|---|---|---|
| Bencode parse only | 18 | 0.7 ms |
| Full load, first version | 170,055 (17 per file) | 11.6 ms |
| Full load, prefix-tree resolver | 80,758 (8 per file) | 7.1 ms |

The 39% gain is from a Criterion baseline comparison in one session. The machine is shared, so absolute numbers vary by tens of percent.

## Open

- Hybrid and v2 validation, symlink target validation, URL validation: later milestones.
- Remaining cost is spread over sanitising, string allocation and hashing; not optimised further without a reason.
- Non-UTF-8 names are lossily replaced, not preserved.
