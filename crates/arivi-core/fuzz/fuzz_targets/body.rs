/// Parses a torrent and checks every invariant the rest of Arivi relies on.
pub fn check(data: &[u8]) {
    let Ok(torrent) = arivi_core::Torrent::from_bytes(data) else { return };
    let info = torrent.info();
    let layout = info.layout();
    let mut offset = 0;
    let mut seen = std::collections::HashSet::new();
    for file in info.files() {
        assert_eq!(file.offset(), offset);
        offset += file.length();
        for part in file.path().components() {
            assert!(!part.is_empty() && part != "." && part != "..");
            assert!(!part.contains(['/', '\\', '\0']));
        }
        assert!(seen.insert(file.path().to_string()));
    }
    assert_eq!(offset, layout.total_length());
    for i in 0..layout.num_pieces() {
        let piece = arivi_core::PieceIndex::new(i);
        assert!(info.piece_hash(piece).is_some());
        assert!(layout.piece_size(piece).is_some_and(|s| s > 0));
    }
    let again = arivi_core::Info::from_bytes(info.raw()).expect("raw info parses");
    assert_eq!(again.info_hash(), info.info_hash());
}
