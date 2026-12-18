# Milestone 1: Bencode (awaiting review)

Done: decoder, encoder, limits, unit and property tests, fuzz target, benchmarks.

- Fuzzing: `cargo +nightly fuzz run parse` in `crates/arivi-bencode`. One 60 s run without sanitizers: 6.2 million inputs, no failures.
- libtorrent `test/test_torrents` via `cargo run --example check`: see ADR 0002 on trailing data.
- Open: node size; allocation counts not measured; no side-by-side benchmark with libtorrent.
