# Development setup

Install Rust with rustup; `rust-toolchain.toml` selects the version. Checks: see CONTRIBUTING.md.
Testing and benchmarking strategy: overview.md, section 10.

## Sanitizers and fuzzing

Needs a compiler with sanitizer support. `RUSTC_BOOTSTRAP=1` lets a stable compiler use the nightly flags.
Distro Rust packages omit the runtimes: install `libclang-rt-<n>-dev` and copy `libclang_rt.{asan,lsan,msan}-x86_64.a` to `<sysroot>/lib/rustlib/x86_64-unknown-linux-gnu/lib/librustc-stable_rt.{asan,lsan,msan}.a`. With rustup nightly this is not needed.

    cd crates/arivi-bencode
    cargo fuzz run -s address parse                 # AddressSanitizer and leaks
    cd fuzz && RUSTFLAGS='-Zsanitizer=memory -Zsanitizer-memory-track-origins' \
      cargo build --release --bin replay --target x86_64-unknown-linux-gnu -Zbuild-std
    target/x86_64-unknown-linux-gnu/release/replay corpus/parse/*   # MemorySanitizer

Fuzz targets exist for `arivi-bencode` (`parse`), `arivi-core` (`torrent`) and `arivi-protocol` (`magnet`). Each has a `replay` binary
for MemorySanitizer, built as shown above from that crate's `fuzz` directory. Seed corpora are the libtorrent fixtures and a few magnet links.
Allocation tests: `cargo test -p <crate> --test allocations -- --nocapture`.

## Checking Windows from another OS

A Windows standard library must match the compiler version exactly. With a matching toolchain that has the target installed
(`rustup target add x86_64-pc-windows-gnu`):

    cargo check --workspace --all-targets --target x86_64-pc-windows-gnu
    cargo clippy -p arivi-storage --all-targets --target x86_64-pc-windows-gnu -- -D warnings

This compiles Windows-only code but does not run it; CI on `windows-latest` runs the tests. Sanitizers for test binaries:
`RUSTFLAGS=-Zsanitizer=address cargo test --target x86_64-unknown-linux-gnu` (add `-Zbuild-std` and `memory` for MemorySanitizer;
use `--lib --tests`, since doc-tests do not support sanitizers).

## Wire protocol test vectors

`tools/gen_wire_vectors.py` is an independent encoder written from the BEP text. Regenerate the fixture with
`python3 tools/gen_wire_vectors.py > crates/arivi-protocol/tests/fixtures/wire_vectors.txt`; the Rust tests check Arivi against it.

## Reference tracker

`tools/reference_tracker.sh` installs the npm package `bittorrent-tracker` (needs Node.js), serves HTTP and UDP on loopback and runs
`crates/arivi-protocol/tests/reference_tracker.rs` against it. The test is ignored in a normal `cargo test`.
