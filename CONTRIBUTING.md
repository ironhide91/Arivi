# Contributing

No `unsafe` in Arivi source. Before every commit:

    cargo fmt --all -- --check
    cargo clippy --workspace --all-targets --all-features -- -D warnings
    cargo test --workspace --all-features

Significant design changes get a record in `docs/decisions/` first.
