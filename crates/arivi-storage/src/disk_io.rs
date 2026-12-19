//! The asynchronous face of storage.
//!
//! Disk calls block, so they never run on Tokio's worker threads. Instead a few
//! dedicated threads take jobs from bounded queues: one pool for reads and writes,
//! a separate one for hashing, as in libtorrent, so that slow hashing cannot delay
//! uploads. Callers get a future that completes when the job is done.
//!
//! Back-pressure has two levels. The queues hold a limited number of jobs, and a
//! byte budget limits how much written data may wait in memory. When either is
//! exhausted, submitting a job waits, which in turn stops the peer connection from
//! reading more from its socket.

use std::collections::VecDeque;
use std::future::Future;
use std::pin::Pin;
use std::sync::{Arc, Mutex, PoisonError};
use std::task::{Context, Poll};
use std::thread::JoinHandle;

use arivi_core::PieceIndex;
use bytes::Bytes;
use tokio::sync::{OwnedSemaphorePermit, Semaphore, mpsc, oneshot};

use crate::error::StorageError;
use crate::hash_check::PieceVerdict;
use crate::piece_storage::Storage;

/// Sizing of the disk service. The defaults follow libtorrent where it has a counterpart.
#[derive(Debug, Clone, Copy)]
pub struct DiskConfig {
    /// Threads for reads and writes.
    pub io_threads: usize,
    /// Threads for hashing.
    pub hash_threads: usize,
    /// Jobs that may wait in each queue.
    pub queue_depth: usize,
    /// Bytes of written data that may wait in memory (libtorrent: 100 MiB).
    pub max_queued_bytes: usize,
}

impl Default for DiskConfig {
    fn default() -> Self {
        Self {
            io_threads: 4,
            hash_threads: 2,
            queue_depth: 128,
            max_queued_bytes: 100 * 1024 * 1024,
        }
    }
}

type Reply<T> = oneshot::Sender<Result<T, StorageError>>;

enum Job {
    Write {
        storage: Arc<Storage>,
        piece: PieceIndex,
        offset: u32,
        data: Bytes,
        permit: OwnedSemaphorePermit,
        reply: Reply<()>,
    },
    Read {
        storage: Arc<Storage>,
        piece: PieceIndex,
        offset: u32,
        len: u32,
        reply: Reply<Bytes>,
    },
    Verify {
        storage: Arc<Storage>,
        piece: PieceIndex,
        reply: Reply<PieceVerdict>,
    },
    Stop,
}

/// A job that has been queued. Await it for the result.
#[derive(Debug)]
pub struct Completion<T>(oneshot::Receiver<Result<T, StorageError>>);

impl<T> Future for Completion<T> {
    type Output = Result<T, StorageError>;

    fn poll(self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<Self::Output> {
        match Pin::new(&mut self.get_mut().0).poll(cx) {
            Poll::Ready(Ok(result)) => Poll::Ready(result),
            // The worker went away without answering: the service shut down.
            Poll::Ready(Err(_)) => Poll::Ready(Err(StorageError::Closed)),
            Poll::Pending => Poll::Pending,
        }
    }
}

struct Shared {
    io: mpsc::Sender<Job>,
    hash: mpsc::Sender<Job>,
    budget: Arc<Semaphore>,
    budget_total: usize,
}

/// Tells [`DiskIo::shutdown`] that a worker has finished, even if it panicked.
struct ExitGuard(mpsc::UnboundedSender<()>);

impl Drop for ExitGuard {
    fn drop(&mut self) {
        let _ = self.0.send(());
    }
}

/// The disk service: owns the worker threads. Create one per program.
pub struct DiskIo {
    shared: Arc<Shared>,
    config: DiskConfig,
    workers: Vec<JoinHandle<()>>,
    exits: mpsc::UnboundedReceiver<()>,
}

impl DiskIo {
    /// Starts the worker threads.
    pub fn start(config: DiskConfig) -> std::io::Result<Self> {
        let depth = config.queue_depth.max(1);
        let (io_tx, io_rx) = mpsc::channel(depth);
        let (hash_tx, hash_rx) = mpsc::channel(depth);
        let (exit_tx, exits) = mpsc::unbounded_channel();
        let mut workers = Vec::new();
        for (name, count, rx) in [
            ("io", config.io_threads.max(1), Arc::new(Mutex::new(io_rx))),
            (
                "hash",
                config.hash_threads.max(1),
                Arc::new(Mutex::new(hash_rx)),
            ),
        ] {
            for n in 0..count {
                let rx = Arc::clone(&rx);
                let guard = ExitGuard(exit_tx.clone());
                let handle = std::thread::Builder::new()
                    .name(format!("arivi-disk-{name}-{n}"))
                    .spawn(move || worker(&rx, guard))?;
                workers.push(handle);
            }
        }
        let budget_total = config.max_queued_bytes.max(1);
        let shared = Arc::new(Shared {
            io: io_tx,
            hash: hash_tx,
            budget: Arc::new(Semaphore::new(budget_total)),
            budget_total,
        });
        Ok(Self {
            shared,
            config,
            workers,
            exits,
        })
    }

    /// A handle for one torrent's storage. Handles are cheap to clone.
    pub fn attach(&self, storage: Arc<Storage>) -> TorrentDisk {
        TorrentDisk {
            storage,
            shared: Arc::clone(&self.shared),
        }
    }

    /// Finishes queued work, stops the threads and makes further requests fail with
    /// [`StorageError::Closed`].
    pub async fn shutdown(mut self) {
        let stops = [
            (&self.shared.io, self.config.io_threads.max(1)),
            (&self.shared.hash, self.config.hash_threads.max(1)),
        ];
        for (queue, count) in stops {
            for _ in 0..count {
                let _ = queue.send(Job::Stop).await;
            }
        }
        for _ in 0..self.workers.len() {
            self.exits.recv().await;
        }
        for handle in self.workers.drain(..) {
            let _ = handle.join(); // already finished, so this does not block
        }
    }
}

fn worker(queue: &Mutex<mpsc::Receiver<Job>>, _guard: ExitGuard) {
    let mut scratch = Vec::new();
    loop {
        // Workers take turns waiting; the lock is released before the job runs.
        let job = queue
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .blocking_recv();
        match job {
            None | Some(Job::Stop) => return,
            Some(Job::Write {
                storage,
                piece,
                offset,
                data,
                permit,
                reply,
            }) => {
                let result = storage.write_block(piece, offset, &data);
                drop(permit);
                let _ = reply.send(result);
            }
            Some(Job::Read {
                storage,
                piece,
                offset,
                len,
                reply,
            }) => {
                let mut buffer = vec![0; len as usize];
                let result = storage
                    .read_block(piece, offset, &mut buffer)
                    .map(|()| Bytes::from(buffer));
                let _ = reply.send(result);
            }
            Some(Job::Verify {
                storage,
                piece,
                reply,
            }) => {
                let _ = reply.send(storage.verify_piece_with(piece, &mut scratch));
            }
        }
    }
}

/// One torrent's view of the disk service.
#[derive(Clone)]
pub struct TorrentDisk {
    storage: Arc<Storage>,
    shared: Arc<Shared>,
}

impl TorrentDisk {
    /// The underlying blocking storage.
    pub fn storage(&self) -> &Arc<Storage> {
        &self.storage
    }

    /// Bytes of the write budget not currently in use.
    pub fn available_budget(&self) -> usize {
        self.shared.budget.available_permits()
    }

    /// Queues a write. Returns once the job is queued, which is when back-pressure
    /// applies; await the [`Completion`] to learn whether the write succeeded.
    pub async fn write_block(
        &self,
        piece: PieceIndex,
        offset: u32,
        data: Bytes,
    ) -> Result<Completion<()>, StorageError> {
        let len = u32::try_from(data.len()).map_err(|_| StorageError::OutOfRange)?;
        self.storage.map().check_range(piece, offset, len)?;
        // A write larger than the whole budget would wait forever, so it takes all of it.
        let wanted = u32::try_from(data.len().min(self.shared.budget_total))
            .map_err(|_| StorageError::OutOfRange)?;
        let permit = Arc::clone(&self.shared.budget)
            .acquire_many_owned(wanted)
            .await
            .map_err(|_| StorageError::Closed)?;
        let (reply, rx) = oneshot::channel();
        let job = Job::Write {
            storage: Arc::clone(&self.storage),
            piece,
            offset,
            data,
            permit,
            reply,
        };
        self.shared
            .io
            .send(job)
            .await
            .map_err(|_| StorageError::Closed)?;
        Ok(Completion(rx))
    }

    /// Queues a read.
    pub async fn read_block(
        &self,
        piece: PieceIndex,
        offset: u32,
        len: u32,
    ) -> Result<Completion<Bytes>, StorageError> {
        self.storage.map().check_range(piece, offset, len)?;
        let (reply, rx) = oneshot::channel();
        let job = Job::Read {
            storage: Arc::clone(&self.storage),
            piece,
            offset,
            len,
            reply,
        };
        self.shared
            .io
            .send(job)
            .await
            .map_err(|_| StorageError::Closed)?;
        Ok(Completion(rx))
    }

    /// Queues hashing of a piece on the hashing threads.
    pub async fn verify_piece(
        &self,
        piece: PieceIndex,
    ) -> Result<Completion<PieceVerdict>, StorageError> {
        self.storage
            .map()
            .layout()
            .piece_size(piece)
            .ok_or(StorageError::OutOfRange)?;
        let (reply, rx) = oneshot::channel();
        let job = Job::Verify {
            storage: Arc::clone(&self.storage),
            piece,
            reply,
        };
        self.shared
            .hash
            .send(job)
            .await
            .map_err(|_| StorageError::Closed)?;
        Ok(Completion(rx))
    }

    /// Verifies every piece, keeping up to `window` checks in flight.
    pub async fn recheck(&self, window: usize) -> Result<Vec<PieceVerdict>, StorageError> {
        let total = self.storage.map().layout().num_pieces();
        let window = window.max(1);
        let mut pending = VecDeque::new();
        let mut verdicts = Vec::with_capacity(total as usize);
        for index in 0..total {
            if pending.len() >= window
                && let Some(done) = pending.pop_front()
            {
                verdicts.push(done.await?);
            }
            pending.push_back(self.verify_piece(PieceIndex::new(index)).await?);
        }
        while let Some(done) = pending.pop_front() {
            verdicts.push(done.await?);
        }
        Ok(verdicts)
    }
}
