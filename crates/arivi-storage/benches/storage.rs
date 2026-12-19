//! Storage throughput. Files live in the page cache, so this measures Arivi's own
//! overhead (mapping, locking, hashing, thread hand-off), not disk hardware.

#[path = "../tests/common/mod.rs"]
mod common;

use std::hint::black_box;
use std::sync::Arc;

use arivi_core::PieceIndex;
use arivi_storage::{DiskConfig, DiskIo, FileMap, Storage, StorageConfig};
use bytes::Bytes;
use common::{blocks, build, build_without_content, file};
use criterion::{Criterion, Throughput, criterion_group, criterion_main};
use sha1::{Digest, Sha1};

const MIB: usize = 1024 * 1024;

fn bench(c: &mut Criterion) {
    // 64 MiB in 4 files, 4 MiB pieces.
    let fixture = build(
        &[
            file(&["a"], 20 * MIB),
            file(&["b"], 20 * MIB),
            file(&["c"], 20 * MIB),
            file(&["d"], 4 * MIB),
        ],
        (4 * MIB) as u32,
    );
    let dir = tempfile::tempdir().expect("tempdir");
    let storage = Arc::new(
        Storage::new(
            Arc::clone(&fixture.info),
            dir.path(),
            StorageConfig::default(),
        )
        .expect("storage"),
    );
    let all = blocks(&fixture, 16_384);
    for (piece, offset, range) in &all {
        storage
            .write_block(*piece, *offset, &fixture.content[range.clone()])
            .expect("write");
    }

    let mut group = c.benchmark_group("hashing");
    group.throughput(Throughput::Bytes((4 * MIB) as u64));
    let piece_data = &fixture.content[..4 * MIB];
    group.bench_function("sha1_only_4MiB", |b| {
        b.iter(|| Sha1::digest(black_box(piece_data)))
    });
    let mut scratch = Vec::new();
    group.bench_function("verify_piece_4MiB", |b| {
        b.iter(|| storage.verify_piece_with(black_box(PieceIndex::new(3)), &mut scratch))
    });
    group.finish();

    let mut group = c.benchmark_group("blocks_16KiB");
    group.throughput(Throughput::Bytes(16_384));
    let mut next = 0usize;
    group.bench_function("write", |b| {
        b.iter(|| {
            let (piece, offset, range) = &all[next % all.len()];
            next += 1;
            storage.write_block(*piece, *offset, black_box(&fixture.content[range.clone()]))
        })
    });
    let mut buffer = vec![0u8; 16_384];
    group.bench_function("read", |b| {
        b.iter(|| {
            let (piece, offset, _) = &all[next % all.len()];
            next += 1;
            storage.read_block(*piece, *offset, black_box(&mut buffer))
        })
    });
    group.finish();

    // The same 16 KiB write, but through the queues and worker threads.
    let runtime = tokio::runtime::Builder::new_current_thread()
        .build()
        .expect("runtime");
    let io = DiskIo::start(DiskConfig::default()).expect("threads");
    let disk = io.attach(Arc::clone(&storage));
    let mut group = c.benchmark_group("async_16KiB");
    group.throughput(Throughput::Bytes(16_384));
    group.bench_function("write_and_wait", |b| {
        b.iter(|| {
            let (piece, offset, range) = &all[next % all.len()];
            next += 1;
            let data = Bytes::copy_from_slice(&fixture.content[range.clone()]);
            runtime.block_on(async { disk.write_block(*piece, *offset, data).await?.await })
        })
    });
    group.bench_function("64_writes_in_flight", |b| {
        b.iter(|| {
            runtime.block_on(async {
                let mut pending = Vec::with_capacity(64);
                for (piece, offset, range) in all.iter().cycle().skip(next).take(64) {
                    let data = Bytes::copy_from_slice(&fixture.content[range.clone()]);
                    pending.push(disk.write_block(*piece, *offset, data).await);
                }
                for done in pending {
                    let _ = done?.await;
                }
                Ok::<_, arivi_storage::StorageError>(())
            })
        })
    });
    group.finish();
    runtime.block_on(io.shutdown());

    // Mapping a request in a torrent with 100,000 files.
    let many: Vec<_> = (0..100_000)
        .map(|i| file(&[&format!("f{i}")], 1000))
        .collect();
    let info = build_without_content(&many, 16_384);
    let map = FileMap::new(&info);
    let pieces = map.layout().num_pieces();
    let mut group = c.benchmark_group("mapping_100k_files");
    let mut piece = 0u32;
    group.bench_function("slices_16KiB", |b| {
        b.iter(|| {
            piece = (piece + 7919) % pieces;
            map.slices(
                PieceIndex::new(piece),
                0,
                16_384.min(
                    map.layout()
                        .piece_size(PieceIndex::new(piece))
                        .expect("piece"),
                ),
            )
            .map(|s| s.count())
        })
    });
    group.finish();
}

criterion_group!(benches, bench);
criterion_main!(benches);
