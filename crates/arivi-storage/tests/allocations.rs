//! Counts heap allocations on the hot paths. One test only: counters are process-wide.

#![forbid(unsafe_code)]

mod common;

use std::hint::black_box;
use std::sync::Arc;

use arivi_core::PieceIndex;
use arivi_storage::{Storage, StorageConfig};
use common::{blocks, build, file};

#[global_allocator]
static ALLOC: dhat::Alloc = dhat::Alloc;

fn allocations(f: impl FnOnce()) -> u64 {
    let before = dhat::HeapStats::get().total_blocks;
    f();
    dhat::HeapStats::get().total_blocks - before
}

#[test]
fn hot_paths_do_not_allocate() {
    let _profiler = dhat::Profiler::builder().testing().build();
    let fixture = build(&[file(&["a"], 300_000), file(&["b", "c"], 500_000)], 65_536);
    let dir = tempfile::tempdir().expect("tempdir");
    let storage = Storage::new(
        Arc::clone(&fixture.info),
        dir.path(),
        StorageConfig::default(),
    )
    .expect("storage");
    let all = blocks(&fixture, 16_384);

    // The first pass opens the files and creates directories, which allocates; later passes must not.
    for (piece, offset, range) in &all {
        storage
            .write_block(*piece, *offset, &fixture.content[range.clone()])
            .expect("write");
    }
    let mut scratch = Vec::new();
    let pieces = storage.map().layout().num_pieces();
    for piece in 0..pieces {
        storage
            .verify_piece_with(PieceIndex::new(piece), &mut scratch)
            .expect("verify");
    }

    let writes = allocations(|| {
        for (piece, offset, range) in &all {
            storage
                .write_block(*piece, *offset, black_box(&fixture.content[range.clone()]))
                .expect("write");
        }
    });
    let mut buffer = vec![0u8; 16_384];
    let reads = allocations(|| {
        for (piece, offset, _) in &all {
            let len = storage
                .map()
                .layout()
                .block_size(*piece, *offset / 16_384)
                .expect("block") as usize;
            storage
                .read_block(*piece, *offset, black_box(&mut buffer[..len]))
                .expect("read");
        }
    });
    let verifies = allocations(|| {
        for piece in 0..pieces {
            storage
                .verify_piece_with(PieceIndex::new(piece), &mut scratch)
                .expect("verify");
        }
    });
    let mapping = allocations(|| {
        for (piece, offset, _) in &all {
            black_box(
                storage
                    .map()
                    .slices(*piece, *offset, 100)
                    .expect("range")
                    .count(),
            );
        }
    });
    let cold_verify = allocations(|| {
        storage.verify_piece(PieceIndex::new(0)).expect("verify");
    });
    println!(
        "{} blocks, {pieces} pieces: write {writes} allocs, read {reads}, verify (reused buffer) {verifies}, slices {mapping}; verify with a fresh buffer: {cold_verify}",
        all.len()
    );
    assert_eq!((writes, reads, verifies, mapping), (0, 0, 0, 0));
}
