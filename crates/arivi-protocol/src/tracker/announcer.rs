//! The task that keeps one torrent announced to its trackers.

use std::net::SocketAddr;
use std::sync::Arc;
use std::time::Duration;

use tokio::sync::{mpsc, oneshot, watch};
use tokio::task::{JoinHandle, JoinSet};
use tokio::time::{Instant, sleep_until, timeout};

use super::error::TrackerError;
use super::list::{ListConfig, Selection, TrackerId, TrackerList};
use super::transport::TrackerTransport;
use super::types::{AnnounceEvent, AnnounceRequest, ScrapeEntry};
use crate::wire::PeerId;

/// Transfer totals reported to trackers. Update them through a [`watch`] channel; the
/// announcer reads the latest value whenever it announces.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct TransferStats {
    /// Bytes uploaded.
    pub uploaded: u64,
    /// Bytes downloaded.
    pub downloaded: u64,
    /// Bytes still missing.
    pub left: u64,
}

/// Settings of an announcer.
#[derive(Debug, Clone, Copy)]
pub struct AnnouncerConfig {
    /// Tier and retry behaviour.
    pub list: ListConfig,
    /// The port peers should connect to.
    pub listen_port: u16,
    /// Peers requested per announce.
    pub num_want: Option<u32>,
    /// Sent as the `key`; keep it constant for the life of the torrent session.
    pub key: u32,
    /// How long `stopped` announces may take. libtorrent: 5 s.
    pub stop_timeout: Duration,
}

impl AnnouncerConfig {
    /// Defaults for a given listen port and key.
    pub fn new(listen_port: u16, key: u32) -> Self {
        Self {
            list: ListConfig::default(),
            listen_port,
            num_want: Some(200),
            key,
            stop_timeout: Duration::from_secs(5),
        }
    }
}

/// What the announcer reports to its owner.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum TrackerEvent {
    /// Peers a tracker returned.
    Peers {
        /// The tracker.
        tracker: String,
        /// The addresses, without duplicates.
        peers: Vec<SocketAddr>,
    },
    /// An announce succeeded.
    Announced {
        /// The tracker.
        tracker: String,
        /// Time until the next regular announce.
        interval: Duration,
        /// Seeders, if reported.
        seeders: Option<u32>,
        /// Leechers, if reported.
        leechers: Option<u32>,
        /// A tracker warning.
        warning: Option<String>,
    },
    /// An announce or scrape failed.
    Failed {
        /// The tracker.
        tracker: String,
        /// What went wrong.
        error: String,
        /// Failures in a row for this tracker.
        fails: u32,
    },
    /// A scrape answered.
    Scraped {
        /// The tracker.
        tracker: String,
        /// Its counts.
        entry: ScrapeEntry,
    },
}

enum Command {
    Completed,
    Reannounce,
    Scrape,
    Stop(oneshot::Sender<()>),
}

/// Controls a running announcer. Dropping it without calling [`AnnouncerHandle::stop`] still
/// stops the announcer, but nobody waits for the `stopped` announces to finish.
#[derive(Debug)]
pub struct AnnouncerHandle {
    commands: mpsc::Sender<Command>,
    task: JoinHandle<()>,
}

impl AnnouncerHandle {
    /// The download finished: tell the trackers.
    pub async fn completed(&self) {
        let _ = self.commands.send(Command::Completed).await;
    }

    /// Announce again now, ignoring intervals.
    pub async fn reannounce(&self) {
        let _ = self.commands.send(Command::Reannounce).await;
    }

    /// Ask a tracker for the torrent's counts; the answer arrives as [`TrackerEvent::Scraped`].
    pub async fn scrape(&self) {
        let _ = self.commands.send(Command::Scrape).await;
    }

    /// Sends `stopped` to the trackers that were told we started and waits until done or timed out.
    pub async fn stop(self) {
        let (ack, done) = oneshot::channel();
        if self.commands.send(Command::Stop(ack)).await.is_ok() {
            let _ = done.await;
        }
        let _ = self.task.await;
    }
}

struct Announcer<T> {
    transport: Arc<T>,
    list: TrackerList,
    info_hash: [u8; 20],
    peer_id: PeerId,
    config: AnnouncerConfig,
    stats: watch::Receiver<TransferStats>,
    events: mpsc::Sender<TrackerEvent>,
}

/// Starts announcing a torrent. `tiers` are announce URLs as in a torrent's `announce-list`;
/// unusable ones are skipped. Needs a Tokio runtime.
pub fn spawn_announcer<T: TrackerTransport>(
    transport: Arc<T>,
    tiers: &[Vec<String>],
    info_hash: [u8; 20],
    peer_id: PeerId,
    config: AnnouncerConfig,
    stats: watch::Receiver<TransferStats>,
    events: mpsc::Sender<TrackerEvent>,
) -> AnnouncerHandle {
    let list = TrackerList::new(tiers, config.list, Instant::now());
    let (commands, receiver) = mpsc::channel(16);
    let announcer = Announcer {
        transport,
        list,
        info_hash,
        peer_id,
        config,
        stats,
        events,
    };
    AnnouncerHandle {
        commands,
        task: tokio::spawn(announcer.run(receiver)),
    }
}

impl<T: TrackerTransport> Announcer<T> {
    async fn run(mut self, mut commands: mpsc::Receiver<Command>) {
        let ack = loop {
            let command = match self.list.select(Instant::now()) {
                Selection::Announce(ids) => {
                    self.announce(ids).await;
                    continue;
                }
                Selection::Wait(at) => tokio::select! {
                    () = sleep_until(at) => continue,
                    command = commands.recv() => command,
                },
                Selection::Idle => commands.recv().await,
            };
            match command {
                Some(Command::Completed) => self.list.queue_completed(Instant::now()),
                Some(Command::Reannounce) => self.list.force_reannounce(Instant::now()),
                Some(Command::Scrape) => self.scrape().await,
                Some(Command::Stop(ack)) => break Some(ack),
                None => break None,
            }
        };
        self.send_stopped().await;
        if let Some(ack) = ack {
            let _ = ack.send(());
        }
    }

    fn request(&self, id: TrackerId, event: AnnounceEvent) -> AnnounceRequest {
        let stats = *self.stats.borrow();
        AnnounceRequest {
            info_hash: self.info_hash,
            peer_id: self.peer_id,
            port: self.config.listen_port,
            uploaded: stats.uploaded,
            downloaded: stats.downloaded,
            left: stats.left,
            event,
            num_want: self.config.num_want,
            key: self.config.key,
            tracker_id: self.list.state(id).tracker_id().map(str::to_owned),
        }
    }

    async fn announce(&mut self, ids: Vec<TrackerId>) {
        let mut running = JoinSet::new();
        for &id in &ids {
            let event = self.list.event_for(id);
            let request = self.request(id, event);
            let url = self.list.state(id).url().clone();
            let transport = Arc::clone(&self.transport);
            self.list.begin(id);
            running.spawn(async move { (id, event, transport.announce(&url, &request).await) });
        }
        while let Some(joined) = running.join_next().await {
            let Ok((id, event, result)) = joined else {
                continue;
            };
            let tracker = self.list.state(id).url().to_string();
            let now = Instant::now();
            match result {
                Ok(response) => {
                    self.list.on_success(id, event, now, &response);
                    if !response.peers.is_empty() {
                        self.emit(TrackerEvent::Peers {
                            tracker: tracker.clone(),
                            peers: response.peers.clone(),
                        })
                        .await;
                    }
                    self.emit(TrackerEvent::Announced {
                        tracker,
                        interval: response.interval,
                        seeders: response.seeders,
                        leechers: response.leechers,
                        warning: response.warning,
                    })
                    .await;
                }
                Err(error) => {
                    self.list.on_failure(id, now, &error);
                    let fails = self.list.state(id).fails();
                    self.emit(TrackerEvent::Failed {
                        tracker,
                        error: error.to_string(),
                        fails,
                    })
                    .await;
                }
            }
        }
        // A panicking announce never reports back; do not leave its tracker marked as busy.
        for id in ids {
            if self.list.state(id).is_updating() {
                self.list.on_failure(
                    id,
                    Instant::now(),
                    &TrackerError::Unsupported("announce task failed"),
                );
            }
        }
    }

    async fn scrape(&mut self) {
        let candidate = self
            .list
            .tiers()
            .iter()
            .flatten()
            .copied()
            .find(|&id| self.list.state(id).is_working());
        let Some(id) = candidate.or_else(|| self.list.tiers().iter().flatten().next().copied())
        else {
            return;
        };
        let url = self.list.state(id).url().clone();
        let tracker = url.to_string();
        match self.transport.scrape(&url, &[self.info_hash]).await {
            Ok(entries) => {
                for entry in entries {
                    self.emit(TrackerEvent::Scraped {
                        tracker: tracker.clone(),
                        entry,
                    })
                    .await;
                }
            }
            Err(error) => {
                self.emit(TrackerEvent::Failed {
                    tracker,
                    error: error.to_string(),
                    fails: 0,
                })
                .await
            }
        }
    }

    async fn send_stopped(&mut self) {
        let mut running = JoinSet::new();
        for id in self.list.stop_targets() {
            let request = self.request(id, AnnounceEvent::Stopped);
            let url = self.list.state(id).url().clone();
            let transport = Arc::clone(&self.transport);
            let limit = self.config.stop_timeout;
            running.spawn(async move {
                let _ = timeout(limit, transport.announce(&url, &request)).await;
            });
        }
        while running.join_next().await.is_some() {}
    }

    async fn emit(&self, event: TrackerEvent) {
        // If the owner stopped listening there is nobody to tell; keep announcing regardless.
        let _ = self.events.send(event).await;
    }
}
