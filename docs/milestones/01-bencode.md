# Milestone 1: Bencode (awaiting review)

Done: decoder, encoder, limits, unit and property tests, fuzz target, sanitizer runs, allocation tests, benchmarks.

## Sanitizers

Runtime setup, since distro Rust lacks them: see `docs/architecture/development.md`. Each sanitizer was first checked against a planted bug in a throwaway program.

| Tool | What it finds | Input | Result |
|---|---|---|---|
| AddressSanitizer + LeakSanitizer, under libFuzzer | out-of-bounds, use after free, leaks | 2.65 million runs in 230 s, seeded with the 112 libtorrent test torrents | no findings |
| MemorySanitizer with origin tracking, standard library rebuilt | use of uninitialised memory | 916-input corpus replayed | no findings |
| Plain libFuzzer without sanitizers | panics, round-trip failures | 6.2 million runs earlier | no findings |

Limits: LLVM 20 runtimes with an LLVM 22 compiler (worked). MemorySanitizer cannot run inside libFuzzer here, so it replays the corpus rather than mutating. Arivi's own code has no `unsafe`, so these runs mainly guard dependencies and compiler-level surprises.

## Allocations (`cargo test -p arivi-bencode --test allocations -- --nocapture`)

Measured with `dhat`, whose counting allocator needs no `unsafe` in Arivi.

| Input | Operation | Allocations | Bytes allocated |
|---|---|---|---|
| 10 files, 80 KB | parse | 8 | 8 KB |
| 10,000 files, 499 KB | parse | 17 | 4.2 MB |
| | parse, then copy to owned | 60,038 | 15.4 MB |
| | encode | 17 | 1.0 MB |

Parsing allocates only by doubling its node list, so the count grows with the logarithm of the size, not with the number of values; a 3-value document takes 3. The node list's final capacity is 65,536 nodes of 32 bytes (2 MB), which is where most bytes go. Copying to an owned tree costs about one allocation per string and container, as expected.

## Open

- Node size: 32 bytes against libtorrent's 8. A 16-byte node is possible by parsing integers on demand; not done without a benchmark showing it matters.
- Nothing yet reserves capacity up front; it would cut the 17 allocations at the price of over-reserving.
- No side-by-side benchmark with libtorrent.
