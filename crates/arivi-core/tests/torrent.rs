//! Torrent parsing against libtorrent's test files and hand-built torrents.

use std::collections::{BTreeMap, HashSet};
use std::path::PathBuf;

use arivi_bencode::{Value, encode};
use arivi_core::{FileIndex, Info, InfoHash, Limits, PieceIndex, Torrent, TorrentError};
use proptest::prelude::*;

fn fixture(name: &str) -> Vec<u8> {
    let dir = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../tests/fixtures/libtorrent");
    std::fs::read(dir.join(name)).unwrap_or_else(|e| panic!("{name}: {e}"))
}

fn load(name: &str) -> Torrent {
    Torrent::from_bytes(&fixture(name)).unwrap_or_else(|e| panic!("{name}: {e}"))
}

fn paths(t: &Torrent) -> Vec<String> {
    t.info()
        .files()
        .iter()
        .map(|f| f.path().to_string())
        .collect()
}

/// (file, accepted, why Arivi differs from libtorrent, if it does)
const VERDICTS: &[(&str, bool, &str)] = &[
    ("absolute_filename.torrent", true, ""),
    ("backslash_path.torrent", true, ""),
    ("bad_name.torrent", false, ""),
    ("base.torrent", true, ""),
    ("collection.torrent", true, ""),
    ("collection2.torrent", true, ""),
    ("creation_date.torrent", true, ""),
    ("dht_nodes.torrent", true, ""),
    ("duplicate_files.torrent", true, ""),
    (
        "duplicate_files2.torrent",
        true,
        "libtorrent rejects: v2 half or duplicate-name limit; we use the v1 half / rename",
    ),
    ("duplicate_web_seeds.torrent", true, ""),
    ("empty-files-1.torrent", true, ""),
    ("empty-files-2.torrent", true, ""),
    ("empty-files-3.torrent", true, ""),
    ("empty-files-4.torrent", true, ""),
    ("empty-files-5.torrent", true, ""),
    ("empty_httpseed.torrent", true, ""),
    ("empty_path.torrent", true, ""),
    ("empty_path_multi.torrent", true, ""),
    ("hidden_parent_path.torrent", true, ""),
    ("httpseed.torrent", true, ""),
    ("invalid_directory_name.torrent", true, ""),
    ("invalid_file_size.torrent", false, ""),
    ("invalid_filename.torrent", true, ""),
    ("invalid_filename2.torrent", true, ""),
    ("invalid_info.torrent", false, ""),
    ("invalid_name.torrent", false, ""),
    ("invalid_name2.torrent", true, ""),
    ("invalid_name3.torrent", true, ""),
    ("invalid_path_list.torrent", false, ""),
    ("invalid_piece_len.torrent", false, ""),
    ("invalid_pieces.torrent", false, ""),
    ("invalid_symlink.torrent", false, ""),
    ("large.torrent", true, ""),
    ("large_piece_size.torrent", true, ""),
    ("long_name.torrent", true, ""),
    ("many_pieces.torrent", false, ""),
    ("missing_path_list.torrent", false, ""),
    ("missing_piece_len.torrent", false, ""),
    ("negative_file_size.torrent", false, ""),
    ("negative_piece_len.torrent", false, ""),
    ("negative_size.torrent", false, ""),
    ("no_creation_date.torrent", true, ""),
    ("no_files.torrent", false, ""),
    ("no_name.torrent", false, ""),
    ("overlapping_symlinks.torrent", true, ""),
    ("pad_file.torrent", true, ""),
    ("pad_file_no_path.torrent", true, ""),
    ("parent_path.torrent", true, ""),
    ("sample.torrent", true, ""),
    ("similar.torrent", true, ""),
    ("similar2.torrent", true, ""),
    ("single_multi_file.torrent", true, ""),
    ("slash_path.torrent", true, ""),
    ("slash_path2.torrent", true, ""),
    ("slash_path3.torrent", true, ""),
    ("string.torrent", false, ""),
    ("symlink1.torrent", true, ""),
    ("symlink2.torrent", true, ""),
    ("symlink_filtered_path.torrent", true, ""),
    ("symlink_hop_limit.torrent", true, ""),
    ("symlink_zero_size.torrent", true, ""),
    ("unaligned_pieces.torrent", false, ""),
    ("unordered.torrent", true, ""),
    ("url_list.torrent", true, ""),
    ("url_list2.torrent", true, ""),
    ("url_list3.torrent", true, ""),
    ("url_seed.torrent", true, ""),
    ("url_seed_multi.torrent", true, ""),
    ("url_seed_multi_single_file.torrent", true, ""),
    ("url_seed_multi_space.torrent", true, ""),
    ("url_seed_multi_space_nolist.torrent", true, ""),
    ("v2.torrent", true, ""),
    ("v2_bad_file_alignment.torrent", false, ""),
    (
        "v2_deep_recursion.torrent",
        false,
        "v2-only or too deeply nested",
    ),
    ("v2_empty_file.torrent", true, ""),
    ("v2_empty_filename.torrent", false, ""),
    ("v2_hybrid-missing-tailpad.torrent", true, ""),
    ("v2_hybrid.torrent", true, ""),
    ("v2_identical_files.torrent", true, ""),
    (
        "v2_incomplete_piece_layer.torrent",
        false,
        "v2-only: unsupported until Milestone 12",
    ),
    (
        "v2_invalid_file.torrent",
        true,
        "libtorrent rejects: v2 half or duplicate-name limit; we use the v1 half / rename",
    ),
    (
        "v2_invalid_filename.torrent",
        false,
        "v2-only: unsupported until Milestone 12",
    ),
    (
        "v2_invalid_filename2.torrent",
        false,
        "v2-only: unsupported until Milestone 12",
    ),
    ("v2_invalid_pad_file.torrent", false, ""),
    ("v2_invalid_piece_layer.torrent", false, ""),
    ("v2_invalid_piece_layer_root.torrent", false, ""),
    ("v2_invalid_piece_layer_size.torrent", false, ""),
    (
        "v2_invalid_root_hash.torrent",
        false,
        "v2-only or too deeply nested",
    ),
    ("v2_large_file.torrent", false, ""),
    ("v2_large_offset.torrent", false, ""),
    (
        "v2_mismatching_metadata.torrent",
        true,
        "libtorrent rejects: v2 half or duplicate-name limit; we use the v1 half / rename",
    ),
    ("v2_missing_file_root_invalid_symlink.torrent", false, ""),
    ("v2_multipiece_file.torrent", true, ""),
    (
        "v2_multiple_files.torrent",
        false,
        "v2-only: unsupported until Milestone 12",
    ),
    (
        "v2_no_piece_layers.torrent",
        false,
        "v2-only: unsupported until Milestone 12",
    ),
    ("v2_no_power2_piece.torrent", false, ""),
    ("v2_non_multiple_piece_layer.torrent", false, ""),
    (
        "v2_only.torrent",
        false,
        "v2-only: unsupported until Milestone 12",
    ),
    ("v2_overlong_integer.torrent", false, ""),
    ("v2_piece_layer_invalid_file_hash.torrent", false, ""),
    ("v2_piece_size.torrent", false, ""),
    ("v2_same_root_multi_piece.torrent", false, ""),
    ("v2_same_root_single_piece.torrent", false, ""),
    (
        "v2_symlinks.torrent",
        false,
        "v2-only: unsupported until Milestone 12",
    ),
    ("v2_unknown_piece_layer_entry.torrent", false, ""),
    ("v2_unordered_files.torrent", false, ""),
    ("v2_zero_root.torrent", false, ""),
    ("v2_zero_root_small.torrent", false, ""),
    ("whitespace_url.torrent", true, ""),
    ("zero.torrent", false, ""),
    ("zero2.torrent", false, ""),
];

#[test]
fn verdicts_match_the_recorded_table() {
    for &(name, accepted, why) in VERDICTS {
        let result = Torrent::from_bytes(&fixture(name));
        assert_eq!(
            result.is_ok(),
            accepted,
            "{name} ({why}): {:?}",
            result.err()
        );
    }
    assert_eq!(VERDICTS.len(), 112, "a fixture was added or removed");
}

// Expectations below are copied from libtorrent's test/test_torrent_info.cpp.

#[test]
fn slash_and_backslash_components() {
    assert_eq!(paths(&load("slash_path.torrent")), ["temp/_/_/bar"]);
    assert_eq!(
        paths(&load("slash_path2.torrent")),
        ["temp/abc....def/_/bar"]
    );
    assert_eq!(paths(&load("slash_path3.torrent")), ["temp....abc"]);
    assert_eq!(
        paths(&load("absolute_filename.torrent")),
        ["temp/abcde", "temp/foobar"]
    );
}

#[test]
fn duplicates_are_renamed() {
    assert_eq!(
        paths(&load("duplicate_files.torrent")),
        ["temp/foo/bar.txt", "temp/foo/bar.1.txt"]
    );
    assert_eq!(
        paths(&load("invalid_directory_name.torrent")),
        ["test2/_/foo", "test2/_/foo.1"]
    );
    let many = paths(&load("duplicate_files2.torrent"));
    let unique: HashSet<_> = many.iter().collect();
    assert_eq!(unique.len(), many.len());
}

#[test]
fn empty_name_falls_back_to_the_info_hash() {
    let t = load("invalid_name2.torrent");
    assert_eq!(t.info().name(), "b61560c2918f463768cd122b6d2fdd47b77bdb35");
}

#[test]
fn whitespace_in_trackers_is_trimmed() {
    assert_eq!(
        load("whitespace_url.torrent").trackers()[0][0],
        "udp://test.com/announce"
    );
}

#[test]
fn web_seeds_are_deduplicated() {
    assert_eq!(load("duplicate_web_seeds.torrent").web_seeds().len(), 3);
}

#[test]
fn padding_without_a_path() {
    let t = load("pad_file_no_path.torrent");
    assert_eq!(t.info().files().len(), 2);
    assert_eq!(t.info().files()[1].path().to_string(), ".pad/2124");
    assert!(t.info().files()[1].flags().pad);
}

#[test]
fn symlinks() {
    let t = load("symlink1.torrent");
    let link = t.info().file(FileIndex::new(1)).expect("two files");
    assert!(link.flags().symlink);
    assert_eq!(link.length(), 0);
    assert_eq!(
        link.symlink_target().map(ToString::to_string).as_deref(),
        Some("temp/a/b/bar")
    );
}

#[test]
fn creation_date() {
    assert!(load("creation_date.torrent").creation_date().is_some());
    assert!(load("no_creation_date.torrent").creation_date().is_none());
}

// Hand-built torrents.

fn bytes(s: &str) -> Value {
    Value::Bytes(s.as_bytes().to_vec())
}

fn dict<const N: usize>(entries: [(&str, Value); N]) -> Value {
    Value::Dict(BTreeMap::from(
        entries.map(|(k, v)| (k.as_bytes().to_vec(), v)),
    ))
}

fn file(length: i64, path: &[&str]) -> Value {
    dict([
        ("length", Value::Int(length)),
        ("path", Value::List(path.iter().map(|p| bytes(p)).collect())),
    ])
}

/// A multi-file info dictionary with a correct number of piece hashes.
fn info(files: Vec<Value>, total: i64, piece_length: i64) -> Value {
    let pieces = (total + piece_length - 1) / piece_length;
    let hashes: Vec<u8> = (0..pieces).flat_map(|i| [i as u8; 20]).collect();
    dict([
        ("name", bytes("root")),
        ("piece length", Value::Int(piece_length)),
        ("pieces", Value::Bytes(hashes)),
        ("files", Value::List(files)),
    ])
}

fn torrent(info: Value) -> Vec<u8> {
    encode(&dict([("announce", bytes("http://t/a")), ("info", info)]))
}

#[test]
fn info_hash_covers_the_original_bytes_not_a_re_encoding() {
    // Keys deliberately out of order: re-encoding would sort them and change the hash.
    let raw = b"d6:lengthi5e4:name1:a12:piece lengthi16384e6:pieces20:AAAAAAAAAAAAAAAAAAAAe";
    let mut file = b"d8:announce1:x4:info".to_vec();
    file.extend_from_slice(raw);
    file.push(b'e');
    let t = Torrent::from_bytes(&file).expect("valid");
    let expected: [u8; 20] = {
        use sha1::{Digest, Sha1};
        Sha1::digest(raw).into()
    };
    assert_eq!(
        t.info().info_hash(),
        InfoHash::V1(arivi_core::InfoHashV1::from_bytes(expected))
    );
    assert_eq!(t.info().raw(), raw);
    let again = Info::from_bytes(t.info().raw()).expect("raw bytes parse on their own");
    assert_eq!(again.info_hash(), t.info().info_hash());
}

#[test]
fn offsets_pieces_and_hashes() {
    let files = vec![file(10, &["a"]), file(0, &["b"]), file(30_000, &["c", "d"])];
    let t = Torrent::from_bytes(&torrent(info(files, 30_010, 16_384))).expect("valid");
    let info = t.info();
    let offsets: Vec<_> = info
        .files()
        .iter()
        .map(|f| (f.offset(), f.length()))
        .collect();
    assert_eq!(offsets, [(0, 10), (10, 0), (10, 30_000)]);
    assert_eq!(paths(&t), ["root/a", "root/b", "root/c/d"]);
    assert_eq!(info.layout().num_pieces(), 2);
    assert_eq!(info.piece_hash(PieceIndex::new(0)), Some(&[0u8; 20]));
    assert_eq!(info.piece_hash(PieceIndex::new(1)), Some(&[1u8; 20]));
    assert_eq!(info.piece_hash(PieceIndex::new(2)), None);
    assert!(info.is_multi_file() && !info.is_private());
}

#[test]
fn trailing_bytes_are_ignored() {
    let mut data = torrent(info(vec![file(5, &["a"])], 5, 16_384));
    data.extend_from_slice(b"\n\n");
    assert!(Torrent::from_bytes(&data).is_ok());
}

#[test]
fn announce_list_wins_over_announce() {
    let tiers = Value::List(vec![
        Value::List(vec![bytes(" http://one/a "), bytes("")]),
        Value::List(vec![bytes("udp://two:1/a")]),
        Value::List(vec![]),
    ]);
    let i = info(vec![file(5, &["a"])], 5, 16_384);
    let data = encode(&dict([
        ("announce", bytes("http://t/a")),
        ("announce-list", tiers),
        ("info", i),
    ]));
    let t = Torrent::from_bytes(&data).expect("valid");
    assert_eq!(
        t.trackers(),
        [
            vec!["http://one/a".to_owned()],
            vec!["udp://two:1/a".to_owned()]
        ]
    );
}

#[test]
fn private_flag() {
    let Value::Dict(mut i) = info(vec![file(5, &["a"])], 5, 16_384) else {
        unreachable!()
    };
    i.insert(b"private".to_vec(), Value::Int(1));
    let t = Torrent::from_bytes(&torrent(Value::Dict(i))).expect("valid");
    assert!(t.info().is_private());
}

#[test]
fn single_file_torrent() {
    let i = dict([
        ("name", bytes("movie.mkv")),
        ("length", Value::Int(20_000)),
        ("piece length", Value::Int(16_384)),
        ("pieces", Value::Bytes(vec![0; 40])),
    ]);
    let t = Torrent::from_bytes(&torrent(i)).expect("valid");
    assert!(!t.info().is_multi_file());
    assert_eq!(paths(&t), ["movie.mkv"]);
}

#[test]
fn rejects_invalid_torrents() {
    let err = |data: Vec<u8>| Torrent::from_bytes(&data).expect_err("must be rejected");
    // wrong number of piece hashes
    let Value::Dict(mut i) = info(vec![file(5, &["a"])], 5, 16_384) else {
        unreachable!()
    };
    i.insert(b"pieces".to_vec(), Value::Bytes(vec![0; 40]));
    assert_eq!(err(torrent(Value::Dict(i))), TorrentError::InvalidPieces);
    // negative, zero and overflowing lengths
    assert_eq!(
        err(torrent(info(vec![file(-1, &["a"])], 1, 16_384))),
        TorrentError::InvalidLength
    );
    assert_eq!(
        err(torrent(info(vec![file(0, &["a"])], 1, 16_384))),
        TorrentError::InvalidLength
    );
    let huge = info(
        vec![
            file(i64::MAX, &["a"]),
            file(i64::MAX, &["b"]),
            file(2, &["c"]),
        ],
        1,
        16_384,
    );
    assert!(matches!(
        err(torrent(huge)),
        TorrentError::InvalidLength | TorrentError::Layout(_)
    ));
    // no files, path missing
    assert_eq!(err(torrent(info(vec![], 1, 16_384))), TorrentError::NoFiles);
    let no_path = dict([("length", Value::Int(5))]);
    assert_eq!(
        err(torrent(info(vec![no_path], 5, 16_384))),
        TorrentError::Field("path")
    );
    // not a torrent
    assert_eq!(err(b"i5e".to_vec()), TorrentError::NotADictionary);
    assert_eq!(err(b"de".to_vec()), TorrentError::Field("info"));
    assert!(matches!(err(b"d4:info".to_vec()), TorrentError::Bencode(_)));
}

#[test]
fn limits_are_enforced() {
    let data = torrent(info(vec![file(5, &["a", "b", "c"])], 5, 16_384));
    let shallow = Limits {
        max_path_depth: 2,
        ..Limits::default()
    };
    assert_eq!(
        Torrent::from_bytes_with(&data, &shallow).expect_err("deep"),
        TorrentError::PathTooDeep
    );
    let ok = torrent(info(vec![file(1 << 20, &["a"])], 1 << 20, 16_384));
    let few = Limits {
        max_pieces: 10,
        ..Limits::default()
    };
    assert_eq!(
        Torrent::from_bytes_with(&ok, &few).expect_err("many"),
        TorrentError::TooManyPieces
    );
}

#[test]
fn many_identical_names_stay_fast() {
    let files: Vec<_> = (0..20_000).map(|_| file(1, &["same"])).collect();
    let data = torrent(info(files, 20_000, 16_384));
    let started = std::time::Instant::now();
    let t = Torrent::from_bytes(&data).expect("valid");
    let unique: HashSet<_> = paths(&t).into_iter().collect();
    assert_eq!(unique.len(), 20_000);
    assert!(started.elapsed().as_secs() < 5, "renaming is not linear");
}

const UNSAFE: [char; 5] = ['/', '\\', '\0', '\u{202e}', '\u{200b}'];

fn component() -> impl Strategy<Value = Vec<u8>> {
    prop_oneof![
        any::<Vec<u8>>(),
        "[a-c./\\\\\u{202e}\u{200b} ]{0,8}".prop_map(String::into_bytes),
        Just(b"..".to_vec()),
    ]
}

proptest! {
    /// Whatever the torrent says, paths are safe, unique and conflict-free.
    #[test]
    fn paths_are_always_safe(
        name in component(),
        entries in prop::collection::vec((0i64..50, prop::collection::vec(component(), 1..5)), 1..12),
    ) {
        let mut files: Vec<Value> = entries.iter().map(|(len, parts)| {
            let parts = Value::List(parts.iter().cloned().map(Value::Bytes).collect());
            dict([("length", Value::Int(*len)), ("path", parts)])
        }).collect();
        files.push(file(1, &["anchor"]));
        let total = entries.iter().map(|e| e.0).sum::<i64>() + 1;
        let Value::Dict(mut i) = info(files, total, 16_384) else { unreachable!() };
        i.insert(b"name".to_vec(), Value::Bytes(name));
        let t = Torrent::from_bytes(&torrent(Value::Dict(i)))
            .map_err(|e| TestCaseError::fail(e.to_string()))?;

        let mut seen = HashSet::new();
        let mut dirs = HashSet::new();
        for f in t.info().files() {
            let parts = f.path().components();
            for c in parts {
                prop_assert!(!c.is_empty() && c != "." && c != "..");
                let unsafe_char = c.contains(UNSAFE);
                prop_assert!(!unsafe_char);
                prop_assert!(!c.chars().any(|ch| ch.is_control()));
            }
            prop_assert!(seen.insert(f.path().to_string()), "duplicate {}", f.path());
            for k in 1..parts.len() { dirs.insert(parts[..k].join("/")); }
        }
        prop_assert!(dirs.is_disjoint(&seen), "a file is also a directory");
    }

    #[test]
    fn contiguous_offsets(lengths in prop::collection::vec(0i64..100_000, 1..20)) {
        let files: Vec<_> = lengths.iter().enumerate().map(|(i, l)| file(*l, &[&format!("f{i}")])).collect();
        let total: i64 = lengths.iter().sum();
        prop_assume!(total > 0);
        let t = Torrent::from_bytes(&torrent(info(files, total, 16_384)))
            .map_err(|e| TestCaseError::fail(e.to_string()))?;
        let mut expected = 0;
        for f in t.info().files() {
            prop_assert_eq!(f.offset(), expected);
            expected += f.length();
        }
        prop_assert_eq!(expected, t.info().layout().total_length());
    }

    #[test]
    fn arbitrary_bytes_never_panic(data in prop::collection::vec(any::<u8>(), 0..512)) {
        let _ = Torrent::from_bytes(&data);
        let _ = Info::from_bytes(&data);
    }

    #[test]
    fn mutated_torrents_never_panic(position in 0usize..400, byte in any::<u8>()) {
        let mut data = fixture("duplicate_files.torrent");
        let position = position % data.len();
        data[position] = byte;
        let _ = Torrent::from_bytes(&data);
    }
}
