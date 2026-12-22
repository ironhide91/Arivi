//! The announcer driven by a scripted transport on a virtual clock: hours pass in milliseconds.

use std::net::SocketAddr;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use arivi_protocol::tracker::{
    AnnounceEvent, AnnounceRequest, AnnounceResponse, AnnouncerConfig, AnnouncerHandle,
    ScrapeEntry, TrackerError, TrackerEvent, TrackerTransport, TrackerUrl, TransferStats,
    spawn_announcer,
};
use arivi_protocol::wire::PeerId;
use tokio::sync::{mpsc, watch};
use tokio::time::{Instant, sleep};

#[derive(Clone)]
enum Behavior {
    Answer(AnnounceResponse),
    Fail,
    Hang,
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct Call {
    url: String,
    event: AnnounceEvent,
    left: u64,
    at: Duration,
}

/// Decides how the fake tracker answers: URL, event and how many calls that URL has had.
type Handler = dyn Fn(&str, AnnounceEvent, usize) -> Behavior + Send + Sync;

struct Fake {
    handler: Box<Handler>,
    calls: Mutex<Vec<Call>>,
    started: Instant,
}

impl Fake {
    fn new(
        handler: impl Fn(&str, AnnounceEvent, usize) -> Behavior + Send + Sync + 'static,
    ) -> Arc<Self> {
        Arc::new(Self {
            handler: Box::new(handler),
            calls: Mutex::default(),
            started: Instant::now(),
        })
    }

    fn calls(&self) -> Vec<Call> {
        self.calls.lock().expect("lock").clone()
    }

    fn summary(&self) -> Vec<(String, AnnounceEvent, u64)> {
        self.calls()
            .into_iter()
            .map(|c| {
                (
                    c.url.rsplit('/').nth(1).unwrap_or("").to_owned(),
                    c.event,
                    c.at.as_secs(),
                )
            })
            .collect()
    }
}

impl TrackerTransport for Fake {
    async fn announce(
        &self,
        url: &TrackerUrl,
        request: &AnnounceRequest,
    ) -> Result<AnnounceResponse, TrackerError> {
        let number = {
            let mut calls = self.calls.lock().expect("lock");
            let number = calls.iter().filter(|c| c.url == url.as_str()).count();
            calls.push(Call {
                url: url.to_string(),
                event: request.event,
                left: request.left,
                at: self.started.elapsed(),
            });
            number
        };
        match (self.handler)(url.as_str(), request.event, number) {
            Behavior::Answer(response) => Ok(response),
            Behavior::Fail => Err(TrackerError::Failure("scripted failure".into())),
            Behavior::Hang => std::future::pending().await,
        }
    }

    async fn scrape(
        &self,
        _url: &TrackerUrl,
        info_hashes: &[[u8; 20]],
    ) -> Result<Vec<ScrapeEntry>, TrackerError> {
        Ok(vec![ScrapeEntry {
            info_hash: info_hashes[0],
            seeders: 7,
            leechers: 3,
            completed: 11,
        }])
    }
}

fn answer(interval: u64) -> Behavior {
    Behavior::Answer(AnnounceResponse {
        interval: Duration::from_secs(interval),
        seeders: Some(2),
        leechers: Some(1),
        ..AnnounceResponse::default()
    })
}

fn tiers(spec: &[&[&str]]) -> Vec<Vec<String>> {
    spec.iter()
        .map(|t| t.iter().map(|u| (*u).to_owned()).collect())
        .collect()
}

struct Setup {
    handle: AnnouncerHandle,
    events: mpsc::Receiver<TrackerEvent>,
    stats: watch::Sender<TransferStats>,
}

fn start(fake: &Arc<Fake>, spec: &[&[&str]], tweak: impl FnOnce(&mut AnnouncerConfig)) -> Setup {
    let mut config = AnnouncerConfig::new(6881, 42);
    tweak(&mut config);
    let (stats, stats_rx) = watch::channel(TransferStats {
        uploaded: 0,
        downloaded: 0,
        left: 1000,
    });
    let (tx, events) = mpsc::channel(256);
    let handle = spawn_announcer(
        Arc::clone(fake),
        &tiers(spec),
        [9; 20],
        PeerId::from_bytes([1; 20]),
        config,
        stats_rx,
        tx,
    );
    Setup {
        handle,
        events,
        stats,
    }
}

fn drain(events: &mut mpsc::Receiver<TrackerEvent>) -> Vec<TrackerEvent> {
    std::iter::from_fn(|| events.try_recv().ok()).collect()
}

const A: &str = "http://a.example/announce";
const B: &str = "http://b.example/announce";

fn secs(n: u64) -> Duration {
    Duration::from_secs(n)
}

#[tokio::test(start_paused = true)]
async fn announces_on_start_then_every_interval_and_reports_peers() {
    let peer: SocketAddr = "1.2.3.4:5".parse().expect("addr");
    let fake = Fake::new(move |_, _, _| {
        Behavior::Answer(AnnounceResponse {
            interval: secs(1800),
            peers: vec![peer],
            seeders: Some(2),
            ..AnnounceResponse::default()
        })
    });
    let mut s = start(&fake, &[&[A]], |_| {});
    sleep(secs(1)).await;
    let events = drain(&mut s.events);
    assert!(matches!(&events[0], TrackerEvent::Peers { peers, .. } if *peers == [peer]));
    assert!(
        matches!(&events[1], TrackerEvent::Announced { interval, seeders: Some(2), .. } if *interval == secs(1800))
    );
    sleep(secs(1800)).await;
    sleep(secs(1800)).await;
    assert_eq!(
        fake.summary(),
        [
            ("a.example".to_owned(), AnnounceEvent::Started, 0),
            ("a.example".to_owned(), AnnounceEvent::None, 1800),
            ("a.example".to_owned(), AnnounceEvent::None, 3600)
        ]
    );
}

#[tokio::test(start_paused = true)]
async fn the_five_minute_floor_applies_to_short_intervals() {
    let fake = Fake::new(|_, _, _| answer(10));
    let _s = start(&fake, &[&[A]], |_| {});
    sleep(secs(1000)).await;
    let times: Vec<u64> = fake.calls().iter().map(|c| c.at.as_secs()).collect();
    assert_eq!(times, [0, 300, 600, 900]);
}

#[tokio::test(start_paused = true)]
async fn a_failing_first_tier_falls_back_and_recovers() {
    let fake = Fake::new(|url, _, number| {
        if url == A && number < 2 {
            Behavior::Fail
        } else {
            answer(1800)
        }
    });
    let mut s = start(&fake, &[&[A], &[B]], |_| {});
    sleep(secs(1)).await;
    // A fails, so B is tried at the same instant
    assert_eq!(
        fake.summary(),
        [
            ("a.example".into(), AnnounceEvent::Started, 0),
            ("b.example".into(), AnnounceEvent::Started, 0)
        ]
    );
    let events = drain(&mut s.events);
    assert!(
        events
            .iter()
            .any(|e| matches!(e, TrackerEvent::Failed { fails: 1, .. }))
    );
    // A is retried after the backoff (17.5 s), fails again, then (55 s later) succeeds and becomes the only tracker used
    sleep(secs(200)).await;
    let a_times: Vec<f64> = fake
        .calls()
        .iter()
        .filter(|c| c.url == A)
        .map(|c| c.at.as_secs_f64())
        .collect();
    assert_eq!(a_times, [0.0, 17.5, 72.5]);
    assert!(fake.calls().iter().filter(|c| c.url == B).count() <= 2);
    sleep(secs(3600)).await;
    let late_b = fake
        .calls()
        .iter()
        .filter(|c| c.url == B && c.at > secs(100))
        .count();
    assert_eq!(
        late_b, 0,
        "once the first tier works again the second is left alone"
    );
}

#[tokio::test(start_paused = true)]
async fn completion_is_announced_at_once_with_the_latest_totals() {
    let fake = Fake::new(|_, _, _| answer(1800));
    let s = start(&fake, &[&[A]], |_| {});
    sleep(secs(60)).await;
    s.stats.send_replace(TransferStats {
        uploaded: 5,
        downloaded: 1000,
        left: 0,
    });
    s.handle.completed().await;
    sleep(secs(1)).await;
    let calls = fake.calls();
    assert_eq!(calls.len(), 2);
    assert_eq!(
        (calls[1].event, calls[1].left, calls[1].at.as_secs()),
        (AnnounceEvent::Completed, 0, 60)
    );
    sleep(secs(1800)).await;
    assert_eq!(
        fake.calls()[2].event,
        AnnounceEvent::None,
        "completed is sent once"
    );
}

#[tokio::test(start_paused = true)]
async fn reannounce_ignores_the_interval() {
    let fake = Fake::new(|_, _, _| answer(1800));
    let s = start(&fake, &[&[A]], |_| {});
    sleep(secs(10)).await;
    s.handle.reannounce().await;
    sleep(secs(1)).await;
    assert_eq!(fake.calls().len(), 2);
}

#[tokio::test(start_paused = true)]
async fn stopping_tells_every_tracker_that_started_and_respects_the_timeout() {
    // B accepts announces but never answers `stopped`
    let fake = Fake::new(|url, event, _| {
        if url == B && event == AnnounceEvent::Stopped {
            Behavior::Hang
        } else {
            answer(1800)
        }
    });
    let s = start(&fake, &[&[A, B]], |c| {
        c.list.announce_to_all_trackers = true
    });
    sleep(secs(10)).await;
    let before = Instant::now();
    s.handle.stop().await;
    assert_eq!(before.elapsed(), secs(5), "bounded by the stop timeout");
    let stopped: Vec<_> = fake
        .calls()
        .into_iter()
        .filter(|c| c.event == AnnounceEvent::Stopped)
        .collect();
    assert_eq!(stopped.len(), 2);
    // and nothing is sent afterwards
    let count = fake.calls().len();
    sleep(secs(10_000)).await;
    assert_eq!(fake.calls().len(), count);
}

#[tokio::test(start_paused = true)]
async fn trackers_that_never_answered_are_not_told_we_stopped() {
    let fake = Fake::new(|_, _, _| Behavior::Fail);
    let s = start(&fake, &[&[A]], |_| {});
    sleep(secs(1)).await;
    s.handle.stop().await;
    assert!(
        fake.calls()
            .iter()
            .all(|c| c.event != AnnounceEvent::Stopped)
    );
}

#[tokio::test(start_paused = true)]
async fn dropping_the_handle_still_stops_politely() {
    let fake = Fake::new(|_, _, _| answer(1800));
    let s = start(&fake, &[&[A]], |_| {});
    sleep(secs(10)).await;
    drop(s.handle);
    sleep(secs(1)).await;
    assert_eq!(
        fake.calls().last().map(|c| c.event),
        Some(AnnounceEvent::Stopped)
    );
}

#[tokio::test(start_paused = true)]
async fn scrape_reports_counts() {
    let fake = Fake::new(|_, _, _| answer(1800));
    let mut s = start(&fake, &[&[A]], |_| {});
    sleep(secs(1)).await;
    drain(&mut s.events);
    s.handle.scrape().await;
    sleep(secs(1)).await;
    let events = drain(&mut s.events);
    assert!(
        matches!(events.as_slice(), [TrackerEvent::Scraped { entry, .. }] if entry.seeders == 7 && entry.completed == 11)
    );
}

#[tokio::test(start_paused = true)]
async fn failures_are_reported_with_a_growing_count() {
    let fake = Fake::new(|_, _, _| Behavior::Fail);
    let mut s = start(&fake, &[&[A]], |_| {});
    sleep(secs(300)).await;
    let counts: Vec<u32> = drain(&mut s.events)
        .into_iter()
        .filter_map(|e| {
            if let TrackerEvent::Failed { fails, .. } = e {
                Some(fails)
            } else {
                None
            }
        })
        .collect();
    assert_eq!(counts, [1, 2, 3, 4]);
    let times: Vec<f64> = fake.calls().iter().map(|c| c.at.as_secs_f64()).collect();
    assert_eq!(times, [0.0, 17.5, 72.5, 190.0]);
}

#[tokio::test(start_paused = true)]
async fn a_torrent_without_usable_trackers_just_waits() {
    let fake = Fake::new(|_, _, _| answer(1800));
    let s = start(&fake, &[&["ftp://nope/x"], &[]], |_| {});
    sleep(secs(1000)).await;
    assert!(fake.calls().is_empty());
    s.handle.stop().await;
}
