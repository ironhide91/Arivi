//! Replays files through the fuzz body without libFuzzer, so that MemorySanitizer
//! (which needs every library instrumented) can run on pure Rust code.

#![forbid(unsafe_code)]

fn main() -> std::io::Result<()> {
    let mut count = 0;
    for path in std::env::args_os().skip(1) {
        let data = std::fs::read(path)?;
        if let Ok(doc) = arivi_bencode::parse(&data) {
            let value = doc.root().to_value();
            let encoded = arivi_bencode::encode(&value);
            let again = arivi_bencode::parse(&encoded).map(|d| d.root().to_value());
            assert_eq!(again, Ok(value));
        }
        count += 1;
    }
    println!("replayed {count} inputs");
    Ok(())
}
