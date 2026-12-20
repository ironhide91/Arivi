//! Replays files through the wire fuzz body without libFuzzer, for MemorySanitizer.

#![forbid(unsafe_code)]

mod wire_body;

fn main() -> std::io::Result<()> {
    let mut count = 0;
    for path in std::env::args_os().skip(1) {
        wire_body::check(&std::fs::read(path)?);
        count += 1;
    }
    println!("replayed {count} inputs");
    Ok(())
}
