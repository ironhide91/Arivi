//! Blocking storage: writing, reading, verifying and naming files.

mod common;

use std::fs;
use std::sync::Arc;

use arivi_core::{FileIndex, FilePriorities, FilePriority, PieceIndex};
use arivi_storage::{Allocation, PieceVerdict, Platform, Storage, StorageConfig, StorageError};
use common::{Fixture, blocks, build, file, pad, shuffle};

fn open(fixture: &Fixture, dir: &tempfile::TempDir, config: StorageConfig) -> Storage {
    Storage::new(Arc::clone(&fixture.info), dir.path(), config).expect("storage")
}

fn write_everything(storage: &Storage, fixture: &Fixture, block: u32, seed: u64) {
    let mut all = blocks(fixture, block);
    shuffle(&mut all, seed);
    for (piece, offset, range) in all {
        storage
            .write_block(piece, offset, &fixture.content[range])
            .expect("write");
    }
}

fn verdicts(storage: &Storage) -> Vec<PieceVerdict> {
    let pieces = storage.map().layout().num_pieces();
    (0..pieces)
        .map(|i| storage.verify_piece(PieceIndex::new(i)).expect("verify"))
        .collect()
}

fn standard() -> Fixture {
    build(
        &[
            file(&["x", "a.bin"], 40_000),
            file(&["empty"], 0),
            file(&["y", "z", "c.bin"], 100_000),
            file(&["d"], 5),
        ],
        32_768,
    )
}

#[test]
fn shuffled_blocks_round_trip() {
    let fixture = standard();
    let dir = tempfile::tempdir().expect("tempdir");
    let storage = open(&fixture, &dir, StorageConfig::default());
    // 5000-byte blocks do not line up with pieces or files, so many span two files.
    write_everything(&storage, &fixture, 5000, 7);
    assert!(
        verdicts(&storage)
            .iter()
            .all(|v| *v == PieceVerdict::Verified)
    );
    for (index, range) in fixture.ranges.iter().enumerate() {
        let path = storage
            .paths()
            .full_path(FileIndex::new(index as u32))
            .expect("path");
        if range.is_empty() {
            assert!(!path.exists(), "empty files are only created by initialize");
        } else {
            assert_eq!(
                fs::read(&path).expect("file"),
                fixture.content[range.clone()]
            );
        }
    }
    // read_block returns the same bytes for arbitrary windows, including ones spanning files
    for (piece, offset, len) in [(0, 0, 32_768), (1, 5000, 20_000), (2, 1, 9000), (3, 0, 5)] {
        let piece = PieceIndex::new(piece);
        let mut buf = vec![0; len];
        storage.read_block(piece, offset, &mut buf).expect("read");
        let start =
            storage.map().layout().piece_offset(piece).expect("piece") as usize + offset as usize;
        assert_eq!(buf, fixture.content[start..start + len]);
    }
}

#[test]
fn verdicts_for_missing_partial_and_wrong_data() {
    let fixture = standard();
    let dir = tempfile::tempdir().expect("tempdir");
    let storage = open(&fixture, &dir, StorageConfig::default());
    let piece = PieceIndex::new(0);
    assert_eq!(
        storage.verify_piece(piece).expect("verify"),
        PieceVerdict::Incomplete
    );

    // a short file is incomplete, not wrong
    storage
        .write_block(piece, 0, &fixture.content[..1000])
        .expect("write");
    assert_eq!(
        storage.verify_piece(piece).expect("verify"),
        PieceVerdict::Incomplete
    );

    // the last block alone leaves a hole that reads as zeros: wrong data
    storage
        .write_block(piece, 20_000, &fixture.content[20_000..32_768])
        .expect("write");
    assert_eq!(
        storage.verify_piece(piece).expect("verify"),
        PieceVerdict::Mismatch
    );

    // fill the hole with data that is almost right
    let mut bad = fixture.content[1000..20_000].to_vec();
    bad[100] ^= 1;
    storage.write_block(piece, 1000, &bad).expect("write");
    assert_eq!(
        storage.verify_piece(piece).expect("verify"),
        PieceVerdict::Mismatch
    );

    storage
        .write_block(piece, 1000, &fixture.content[1000..20_000])
        .expect("write");
    assert_eq!(
        storage.verify_piece(piece).expect("verify"),
        PieceVerdict::Verified
    );
}

#[test]
fn padding_is_virtual() {
    // piece 0 = 10_000 bytes of a + 6_384 bytes of padding
    let fixture = build(
        &[file(&["a"], 10_000), pad(6_384), file(&["b"], 20_000)],
        16_384,
    );
    let dir = tempfile::tempdir().expect("tempdir");
    let storage = open(&fixture, &dir, StorageConfig::default());
    storage
        .write_block(PieceIndex::new(0), 0, &fixture.content[..16_384])
        .expect("write");
    assert_eq!(
        storage.verify_piece(PieceIndex::new(0)).expect("verify"),
        PieceVerdict::Verified
    );
    assert!(!dir.path().join("root").join(".pad").exists() && !dir.path().join(".pad").exists());
    let mut buf = vec![1; 6_384];
    storage
        .read_block(PieceIndex::new(0), 10_000, &mut buf)
        .expect("read");
    assert!(buf.iter().all(|b| *b == 0));
    // a piece made only of padding needs no files at all
    let all_pad = build(&[pad(32_768)], 16_384);
    let storage = open(&all_pad, &dir, StorageConfig::default());
    assert!(
        verdicts(&storage)
            .iter()
            .all(|v| *v == PieceVerdict::Verified)
    );
}

#[test]
fn initialize_creates_only_wanted_files() {
    let fixture = standard();
    let dir = tempfile::tempdir().expect("tempdir");
    let config = StorageConfig {
        allocation: Allocation::Full,
        ..StorageConfig::default()
    };
    let storage = open(&fixture, &dir, config);
    let mut priorities = FilePriorities::new(4);
    priorities.set(FileIndex::new(2), FilePriority::SKIP);
    storage.initialize(&priorities).expect("initialize");
    let path = |i| storage.paths().full_path(FileIndex::new(i)).expect("path");
    assert_eq!(
        fs::metadata(path(0)).expect("a").len(),
        40_000,
        "full allocation sets the size"
    );
    assert_eq!(
        fs::metadata(path(1)).expect("empty").len(),
        0,
        "empty files are created"
    );
    assert!(!path(2).exists(), "skipped files are not created");
    assert_eq!(fs::metadata(path(3)).expect("d").len(), 5);
    // sparse mode creates nothing but empty files
    let dir = tempfile::tempdir().expect("tempdir");
    let storage = open(&fixture, &dir, StorageConfig::default());
    storage
        .initialize(&FilePriorities::new(4))
        .expect("initialize");
    assert!(fs::metadata(storage.paths().full_path(FileIndex::new(0)).expect("path")).is_err());
    assert!(
        storage
            .paths()
            .full_path(FileIndex::new(1))
            .expect("path")
            .exists()
    );
}

#[test]
fn few_handles_serve_many_files() {
    let specs: Vec<_> = (0..30)
        .map(|i| file(&[&format!("f{i}")], 3000 + i))
        .collect();
    let fixture = build(&specs, 4096);
    let dir = tempfile::tempdir().expect("tempdir");
    let storage = open(
        &fixture,
        &dir,
        StorageConfig {
            max_open_files: 3,
            ..StorageConfig::default()
        },
    );
    write_everything(&storage, &fixture, 1000, 3);
    assert!(storage.open_file_count() <= 3);
    assert!(
        verdicts(&storage)
            .iter()
            .all(|v| *v == PieceVerdict::Verified)
    );
    assert!(storage.open_file_count() <= 3);
    storage.close_files();
    assert_eq!(storage.open_file_count(), 0);
}

#[test]
fn threads_can_write_at_the_same_time() {
    let fixture = standard();
    let dir = tempfile::tempdir().expect("tempdir");
    let storage = Arc::new(open(
        &fixture,
        &dir,
        StorageConfig {
            max_open_files: 2,
            ..StorageConfig::default()
        },
    ));
    let mut all = blocks(&fixture, 4096);
    shuffle(&mut all, 11);
    std::thread::scope(|scope| {
        for part in all.chunks(all.len().div_ceil(8)) {
            let (storage, fixture) = (&storage, &fixture);
            scope.spawn(move || {
                for (piece, offset, range) in part {
                    storage
                        .write_block(*piece, *offset, &fixture.content[range.clone()])
                        .expect("write");
                }
            });
        }
    });
    assert!(
        verdicts(&storage)
            .iter()
            .all(|v| *v == PieceVerdict::Verified)
    );
    storage.flush().expect("flush");
}

#[test]
fn bad_requests_are_rejected() {
    let fixture = standard();
    let dir = tempfile::tempdir().expect("tempdir");
    let storage = open(&fixture, &dir, StorageConfig::default());
    let mut buf = [0u8; 10];
    let out_of_range = |r: Result<(), StorageError>| matches!(r, Err(StorageError::OutOfRange));
    assert!(out_of_range(storage.write_block(
        PieceIndex::new(99),
        0,
        &[1]
    )));
    assert!(out_of_range(storage.write_block(
        PieceIndex::new(0),
        32_768,
        &[1]
    )));
    assert!(out_of_range(storage.write_block(
        PieceIndex::new(0),
        u32::MAX,
        &[1, 2]
    )));
    assert!(out_of_range(storage.read_block(
        PieceIndex::new(0),
        32_760,
        &mut buf
    )));
    let last = storage.map().layout().num_pieces() - 1;
    assert!(out_of_range(storage.write_block(
        PieceIndex::new(last),
        0,
        &[0; 40_000]
    )));
    assert!(matches!(
        storage.verify_piece(PieceIndex::new(99)),
        Err(StorageError::OutOfRange)
    ));
}

#[test]
fn existing_files_can_be_seeded_without_writing() {
    let fixture = standard();
    let dir = tempfile::tempdir().expect("tempdir");
    let storage = open(&fixture, &dir, StorageConfig::default());
    for (index, range) in fixture.ranges.iter().enumerate() {
        let path = storage
            .paths()
            .full_path(FileIndex::new(index as u32))
            .expect("path");
        fs::create_dir_all(path.parent().expect("parent")).expect("dirs");
        fs::write(path, &fixture.content[range.clone()]).expect("file");
    }
    assert!(
        verdicts(&storage)
            .iter()
            .all(|v| *v == PieceVerdict::Verified)
    );
    // removing one file only affects the pieces that need it
    fs::remove_file(storage.paths().full_path(FileIndex::new(2)).expect("path")).expect("remove");
    storage.close_files();
    // a.bin (bytes 0..40_000) only covers piece 0; every later piece needs c.bin
    use PieceVerdict::{Incomplete, Verified};
    assert_eq!(
        verdicts(&storage),
        [Verified, Incomplete, Incomplete, Incomplete, Incomplete]
    );
}

#[test]
fn windows_names_are_applied_on_any_platform() {
    let specs = [
        file(&["CON"], 10),
        file(&["a:b.txt"], 10),
        file(&["x."], 10),
        file(&["Readme.TXT"], 10),
        file(&["readme.txt"], 10),
        file(&["Dir", "File"], 10),
        file(&["dir", "file"], 10),
    ];
    let fixture = build(&specs, 16_384);
    let dir = tempfile::tempdir().expect("tempdir");
    let names = |platform| {
        let config = StorageConfig {
            platform,
            ..StorageConfig::default()
        };
        let storage = open(&fixture, &dir, config);
        (0..specs.len())
            .map(|i| {
                storage
                    .paths()
                    .relative(FileIndex::new(i as u32))
                    .expect("path")
                    .to_string()
            })
            .collect::<Vec<_>>()
    };
    assert_eq!(
        names(Platform::Windows),
        [
            "root/_CON",
            "root/a_b.txt",
            "root/x_",
            "root/Readme.TXT",
            "root/readme.1.txt",
            "root/Dir/File",
            "root/dir/file.1"
        ]
    );
    // Linux keeps everything, since only the exact same names collide
    assert_eq!(
        names(Platform::Unix),
        [
            "root/CON",
            "root/a:b.txt",
            "root/x.",
            "root/Readme.TXT",
            "root/readme.txt",
            "root/Dir/File",
            "root/dir/file"
        ]
    );
}

#[test]
fn unusable_root_is_an_error_not_a_panic() {
    let fixture = standard();
    let dir = tempfile::tempdir().expect("tempdir");
    let blocker = dir.path().join("blocker");
    fs::write(&blocker, b"a file, not a directory").expect("file");
    let storage = Storage::new(
        Arc::clone(&fixture.info),
        blocker.join("sub"),
        StorageConfig::default(),
    )
    .expect("storage");
    let error = storage
        .write_block(PieceIndex::new(0), 0, &[1, 2, 3])
        .expect_err("cannot create directories");
    assert!(
        matches!(error, StorageError::Io { op: "open", .. }),
        "{error}"
    );
}
