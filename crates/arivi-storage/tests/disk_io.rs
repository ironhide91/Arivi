//! The asynchronous disk service.

mod common;

use std::sync::Arc;

use arivi_core::PieceIndex;
use arivi_storage::{DiskConfig, DiskIo, PieceVerdict, Storage, StorageConfig, StorageError};
use bytes::Bytes;
use common::{Fixture, blocks, build, file, shuffle};

fn setup(
    config: DiskConfig,
) -> (
    Fixture,
    tempfile::TempDir,
    DiskIo,
    arivi_storage::TorrentDisk,
) {
    let fixture = build(
        &[
            file(&["a"], 70_000),
            file(&["b", "c"], 90_000),
            file(&["d"], 1),
        ],
        32_768,
    );
    let dir = tempfile::tempdir().expect("tempdir");
    let storage = Storage::new(
        Arc::clone(&fixture.info),
        dir.path(),
        StorageConfig::default(),
    )
    .expect("storage");
    let io = DiskIo::start(config).expect("threads");
    let disk = io.attach(Arc::new(storage));
    (fixture, dir, io, disk)
}

async fn write_all(disk: &arivi_storage::TorrentDisk, fixture: &Fixture, block: u32) {
    let mut all = blocks(fixture, block);
    shuffle(&mut all, 5);
    let mut pending = Vec::new();
    for (piece, offset, range) in all {
        let data = Bytes::copy_from_slice(&fixture.content[range]);
        pending.push(disk.write_block(piece, offset, data).await.expect("queued"));
    }
    for done in pending {
        done.await.expect("written");
    }
}

#[tokio::test]
async fn write_recheck_and_read() {
    let (fixture, _dir, io, disk) = setup(DiskConfig::default());
    write_all(&disk, &fixture, 16_384).await;
    let verdicts = disk.recheck(4).await.expect("recheck");
    assert_eq!(
        verdicts.len(),
        disk.storage().map().layout().num_pieces() as usize
    );
    assert!(verdicts.iter().all(|v| *v == PieceVerdict::Verified));
    let read = disk
        .read_block(PieceIndex::new(1), 100, 20_000)
        .await
        .expect("queued")
        .await
        .expect("read");
    assert_eq!(read[..], fixture.content[32_768 + 100..32_768 + 20_100]);
    io.shutdown().await;
}

#[tokio::test]
async fn budget_is_returned_after_success_and_failure() {
    let config = DiskConfig {
        max_queued_bytes: 40_000,
        io_threads: 2,
        ..DiskConfig::default()
    };
    let (fixture, _dir, io, disk) = setup(config);
    assert_eq!(disk.available_budget(), 40_000);
    write_all(&disk, &fixture, 16_384).await;
    assert_eq!(
        disk.available_budget(),
        40_000,
        "no budget leaked by successful writes"
    );

    // a write that fails on disk (the root cannot be created) must give its bytes back as well
    let dir = tempfile::tempdir().expect("tempdir");
    let blocker = dir.path().join("blocker");
    std::fs::write(&blocker, b"x").expect("file");
    let broken = Storage::new(
        Arc::clone(&fixture.info),
        blocker.join("sub"),
        StorageConfig::default(),
    )
    .expect("storage");
    let broken = io.attach(Arc::new(broken));
    let done = broken
        .write_block(PieceIndex::new(0), 0, Bytes::from_static(&[1; 1000]))
        .await
        .expect("queued");
    assert!(matches!(done.await, Err(StorageError::Io { .. })));
    assert_eq!(disk.available_budget(), 40_000);

    // a request out of range is refused before it takes any budget
    let refused = disk
        .write_block(PieceIndex::new(0), 32_000, Bytes::from_static(&[0; 5000]))
        .await;
    assert!(matches!(refused, Err(StorageError::OutOfRange)));
    assert_eq!(disk.available_budget(), 40_000);
    io.shutdown().await;
}

#[tokio::test]
async fn a_write_larger_than_the_budget_still_proceeds() {
    let config = DiskConfig {
        max_queued_bytes: 1000,
        ..DiskConfig::default()
    };
    let (fixture, _dir, io, disk) = setup(config);
    let done = disk
        .write_block(
            PieceIndex::new(0),
            0,
            Bytes::copy_from_slice(&fixture.content[..16_384]),
        )
        .await
        .expect("queued");
    done.await.expect("written");
    assert_eq!(disk.available_budget(), 1000);
    io.shutdown().await;
}

#[tokio::test]
async fn small_queues_apply_back_pressure_without_deadlock() {
    let config = DiskConfig {
        queue_depth: 1,
        io_threads: 1,
        hash_threads: 1,
        max_queued_bytes: 16_384,
    };
    let (fixture, _dir, io, disk) = setup(config);
    // many writers at once through a one-slot queue and a one-block budget
    let mut tasks = Vec::new();
    for (piece, offset, range) in blocks(&fixture, 4096) {
        let (disk, data) = (
            disk.clone(),
            Bytes::copy_from_slice(&fixture.content[range]),
        );
        tasks.push(tokio::spawn(async move {
            disk.write_block(piece, offset, data).await?.await
        }));
    }
    for task in tasks {
        task.await.expect("task").expect("write");
    }
    let verdicts = disk.recheck(2).await.expect("recheck");
    assert!(verdicts.iter().all(|v| *v == PieceVerdict::Verified));
    io.shutdown().await;
}

#[tokio::test]
async fn shutdown_finishes_queued_work_then_refuses_more() {
    let (fixture, _dir, io, disk) = setup(DiskConfig::default());
    let queued = disk
        .write_block(
            PieceIndex::new(0),
            0,
            Bytes::copy_from_slice(&fixture.content[..16_384]),
        )
        .await
        .expect("queued");
    io.shutdown().await;
    queued.await.expect("work queued before shutdown completes");
    let late = disk.verify_piece(PieceIndex::new(0)).await;
    assert!(matches!(late, Err(StorageError::Closed)));
    let late = disk.read_block(PieceIndex::new(0), 0, 10).await;
    assert!(matches!(late, Err(StorageError::Closed)));
}

#[tokio::test]
async fn results_are_independent_per_torrent() {
    let (fixture, _dir, io, disk) = setup(DiskConfig::default());
    let other = build(&[file(&["z"], 5000)], 4096);
    let other_dir = tempfile::tempdir().expect("tempdir");
    let other_storage = Storage::new(
        Arc::clone(&other.info),
        other_dir.path(),
        StorageConfig::default(),
    )
    .expect("storage");
    let other_disk = io.attach(Arc::new(other_storage));
    write_all(&disk, &fixture, 16_384).await;
    write_all(&other_disk, &other, 1000).await;
    assert!(
        disk.recheck(3)
            .await
            .expect("recheck")
            .iter()
            .all(|v| *v == PieceVerdict::Verified)
    );
    assert!(
        other_disk
            .recheck(3)
            .await
            .expect("recheck")
            .iter()
            .all(|v| *v == PieceVerdict::Verified)
    );
    io.shutdown().await;
}
