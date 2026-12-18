/// Parses a magnet link and checks that printing and parsing again is stable.
pub fn check(data: &[u8]) {
    let Ok(text) = std::str::from_utf8(data) else { return };
    let Ok(link) = arivi_protocol::magnet::MagnetLink::parse(text) else { return };
    let printed = link.to_string();
    assert_eq!(arivi_protocol::magnet::MagnetLink::parse(&printed), Ok(link));
}
