//! Loads each `.torrent` given on the command line and prints the verdict.

#![forbid(unsafe_code)]

fn main() -> std::io::Result<()> {
    for path in std::env::args_os().skip(1) {
        let name = path
            .to_string_lossy()
            .rsplit('/')
            .next()
            .unwrap_or("")
            .to_owned();
        match arivi_core::Torrent::from_bytes(&std::fs::read(&path)?) {
            Ok(t) => println!(
                "OK   {name} {} files={} pieces={}",
                t.info()
                    .info_hash()
                    .v1()
                    .map(|h| h.to_string())
                    .unwrap_or_default(),
                t.info().files().len(),
                t.info().layout().num_pieces()
            ),
            Err(e) => println!("ERR  {name}: {e}"),
        }
    }
    Ok(())
}
