//! Guards the rule that every Arivi crate root forbids unsafe code.

#![forbid(unsafe_code)]

use std::{fs, io, path::Path};

#[test]
fn every_crate_root_forbids_unsafe_code() -> io::Result<()> {
    let root = Path::new(env!("CARGO_MANIFEST_DIR"));
    let mut roots = vec![root.join("src/main.rs")];
    for entry in fs::read_dir(root.join("crates"))? {
        roots.push(entry?.path().join("src/lib.rs"));
    }
    for path in roots {
        let source = fs::read_to_string(&path)?;
        assert!(
            source.lines().any(|line| line == "#![forbid(unsafe_code)]"),
            "{} does not forbid unsafe code",
            path.display()
        );
    }
    Ok(())
}
