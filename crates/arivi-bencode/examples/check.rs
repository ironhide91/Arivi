//! Parses each file as a `.torrent` would be read: trailing bytes are reported, not fatal.

#![forbid(unsafe_code)]

fn main() -> std::io::Result<()> {
    let (mut ok, mut failed) = (0, 0);
    for path in std::env::args_os().skip(1) {
        let bytes = std::fs::read(&path)?;
        match arivi_bencode::parse_prefix(&bytes, Default::default()) {
            Ok((_, used)) => {
                ok += 1;
                if used != bytes.len() {
                    let name = path.to_string_lossy();
                    println!("{name}: {} trailing byte(s)", bytes.len() - used);
                }
            }
            Err(error) => {
                failed += 1;
                println!(
                    "{}: {error}",
                    path.to_string_lossy().rsplit('/').next().unwrap_or("")
                );
            }
        }
    }
    println!("parsed {ok}, rejected {failed}");
    Ok(())
}
