//! Which tracker to announce to, and when (BEP 12).
//!
//! `TrackerList` holds no sockets and no clock: every method takes the current time, so the
//! whole policy is deterministic and testable. The caller asks [`TrackerList::select`] what
//! to do, performs the announces, and reports the results.
//!
//! Policy: trackers are grouped in tiers. Within a tier they are tried in order; the one that
//! answers is moved to the front. By default only one tracker per tier is used while it works,
//! and lower tiers are consulted only when every tracker of the tiers above is failing.
//! A failing tracker is retried with growing delays (libtorrent's formula), capped at an hour.

use std::time::Duration;

use tokio::time::Instant;

use super::error::TrackerError;
use super::types::{AnnounceEvent, AnnounceResponse};
use super::url::TrackerUrl;

/// Tunable behaviour.
#[derive(Debug, Clone, Copy)]
pub struct ListConfig {
    /// Announce to a tracker in every tier, not only the first tier that works.
    pub announce_to_all_tiers: bool,
    /// Announce to every tracker in a tier, not only the first that works.
    pub announce_to_all_trackers: bool,
    /// Announces are never more frequent than this, whatever the tracker asks. libtorrent: 5 minutes.
    pub min_announce_interval: Duration,
    /// First retry delay after a failure. libtorrent: 5 s.
    pub min_retry_delay: Duration,
    /// Longest retry delay. libtorrent: 60 minutes.
    pub max_retry_delay: Duration,
    /// Growth of the retry delay, in percent of the minimum per failure squared. libtorrent: 250.
    pub backoff_percent: u32,
}

impl Default for ListConfig {
    fn default() -> Self {
        Self {
            announce_to_all_tiers: false,
            announce_to_all_trackers: false,
            min_announce_interval: Duration::from_secs(5 * 60),
            min_retry_delay: Duration::from_secs(5),
            max_retry_delay: Duration::from_secs(60 * 60),
            backoff_percent: 250,
        }
    }
}

/// Identifies a tracker for the lifetime of the list. Stable when tiers are reordered.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub struct TrackerId(usize);

impl TrackerId {
    /// The first tracker that was added; handy in tests and examples.
    pub const fn first() -> Self {
        Self(0)
    }
}

/// What we know about one tracker.
#[derive(Debug, Clone)]
pub struct TrackerState {
    url: TrackerUrl,
    fails: u32,
    working: bool,
    updating: bool,
    start_sent: bool,
    complete_pending: bool,
    next_announce: Instant,
    min_announce: Instant,
    tracker_id: Option<String>,
    last_error: Option<String>,
    seeders: Option<u32>,
    leechers: Option<u32>,
    downloaded: Option<u32>,
}

impl TrackerState {
    /// The URL.
    pub fn url(&self) -> &TrackerUrl {
        &self.url
    }

    /// Failures in a row.
    pub fn fails(&self) -> u32 {
        self.fails
    }

    /// Whether the last announce succeeded.
    pub fn is_working(&self) -> bool {
        self.working
    }

    /// An announce is in flight.
    pub fn is_updating(&self) -> bool {
        self.updating
    }

    /// The last error message.
    pub fn last_error(&self) -> Option<&str> {
        self.last_error.as_deref()
    }

    /// The `tracker id` to send back, if the tracker gave one.
    pub fn tracker_id(&self) -> Option<&str> {
        self.tracker_id.as_deref()
    }

    /// When the next announce is due.
    pub fn next_announce(&self) -> Instant {
        self.next_announce
    }

    /// Seeders the tracker reported.
    pub fn seeders(&self) -> Option<u32> {
        self.seeders
    }

    /// Leechers the tracker reported.
    pub fn leechers(&self) -> Option<u32> {
        self.leechers
    }

    /// Completed downloads the tracker reported.
    pub fn downloaded(&self) -> Option<u32> {
        self.downloaded
    }

    fn event_pending(&self) -> bool {
        !self.start_sent || self.complete_pending
    }

    /// When this tracker next becomes due: not before its interval is over, and not before
    /// the minimum interval unless an event is waiting to be sent.
    fn wake_time(&self) -> Instant {
        if self.event_pending() {
            self.next_announce
        } else {
            self.next_announce.max(self.min_announce)
        }
    }

    fn is_due(&self, now: Instant) -> bool {
        !self.updating
            && now >= self.next_announce
            && (now >= self.min_announce || self.event_pending())
    }
}

/// What to do now.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Selection {
    /// Announce to these trackers now.
    Announce(Vec<TrackerId>),
    /// Nothing is due; look again at this time.
    Wait(Instant),
    /// Nothing to schedule: there are no trackers, or every announce is already in flight and
    /// its result will say what comes next.
    Idle,
}

/// The trackers of one torrent, in tiers.
#[derive(Debug, Clone)]
pub struct TrackerList {
    entries: Vec<TrackerState>,
    tiers: Vec<Vec<TrackerId>>,
    rejected: Vec<(String, String)>,
    config: ListConfig,
}

impl TrackerList {
    /// Builds the list. URLs that cannot be used are skipped and kept in [`TrackerList::rejected`].
    /// Every tracker is due immediately.
    pub fn new<S: AsRef<str>>(tiers: &[Vec<S>], config: ListConfig, now: Instant) -> Self {
        let mut entries = Vec::new();
        let mut result = Vec::new();
        let mut rejected = Vec::new();
        for tier in tiers {
            let mut ids = Vec::new();
            for text in tier {
                match TrackerUrl::parse(text.as_ref()) {
                    Ok(url) if entries.iter().all(|e: &TrackerState| e.url != url) => {
                        ids.push(TrackerId(entries.len()));
                        entries.push(TrackerState {
                            url,
                            fails: 0,
                            working: false,
                            updating: false,
                            start_sent: false,
                            complete_pending: false,
                            next_announce: now,
                            min_announce: now,
                            tracker_id: None,
                            last_error: None,
                            seeders: None,
                            leechers: None,
                            downloaded: None,
                        });
                    }
                    Ok(_) => {} // the same tracker twice
                    Err(e) => rejected.push((text.as_ref().to_owned(), e.to_string())),
                }
            }
            if !ids.is_empty() {
                result.push(ids);
            }
        }
        Self {
            entries,
            tiers: result,
            rejected,
            config,
        }
    }

    /// URLs that were refused, with the reason.
    pub fn rejected(&self) -> &[(String, String)] {
        &self.rejected
    }

    /// Whether there is nothing to announce to.
    pub fn is_empty(&self) -> bool {
        self.entries.is_empty()
    }

    /// A tracker's state.
    pub fn state(&self, id: TrackerId) -> &TrackerState {
        &self.entries[id.0]
    }

    /// The trackers in tier order, as they are tried now.
    pub fn tiers(&self) -> &[Vec<TrackerId>] {
        &self.tiers
    }

    /// The event the next announce to this tracker should carry.
    pub fn event_for(&self, id: TrackerId) -> AnnounceEvent {
        let entry = self.state(id);
        if !entry.start_sent {
            AnnounceEvent::Started
        } else if entry.complete_pending {
            AnnounceEvent::Completed
        } else {
            AnnounceEvent::None
        }
    }

    /// Decides what to announce now. See the module description for the policy.
    pub fn select(&self, now: Instant) -> Selection {
        let mut due = Vec::new();
        let mut wake: Option<Instant> = None;
        let mut soonest = |t: Instant| wake = Some(wake.map_or(t, |w| w.min(t)));

        for tier in &self.tiers {
            let mut tier_covered = false;
            for &id in tier {
                let entry = self.state(id);
                if entry.updating {
                    tier_covered = true;
                } else if entry.is_due(now) {
                    due.push(id);
                    tier_covered = true;
                } else {
                    soonest(entry.wake_time());
                    if entry.working {
                        tier_covered = true;
                    } else {
                        continue; // failing and waiting: the next tracker of the tier may do
                    }
                }
                if !self.config.announce_to_all_trackers {
                    break;
                }
            }
            if tier_covered && !self.config.announce_to_all_tiers {
                break;
            }
        }
        if !due.is_empty() {
            Selection::Announce(due)
        } else if let Some(at) = wake {
            Selection::Wait(at)
        } else {
            Selection::Idle
        }
    }

    /// Marks an announce as started.
    pub fn begin(&mut self, id: TrackerId) {
        self.entries[id.0].updating = true;
    }

    /// Records a successful announce that carried `event`.
    pub fn on_success(
        &mut self,
        id: TrackerId,
        event: AnnounceEvent,
        now: Instant,
        response: &AnnounceResponse,
    ) {
        let interval = response.interval.max(self.config.min_announce_interval);
        let entry = &mut self.entries[id.0];
        entry.fails = 0;
        entry.working = true;
        entry.updating = false;
        entry.start_sent = true;
        entry.last_error = None;
        if event == AnnounceEvent::Completed {
            entry.complete_pending = false;
        }
        entry.min_announce = now + response.min_interval.unwrap_or_default();
        entry.next_announce = (now + interval).max(entry.min_announce);
        if entry.complete_pending {
            entry.next_announce = now; // tell the tracker about completion without waiting for the interval
        }
        if let Some(tracker_id) = &response.tracker_id {
            entry.tracker_id = Some(tracker_id.clone());
        }
        entry.seeders = response.seeders.or(entry.seeders);
        entry.leechers = response.leechers.or(entry.leechers);
        entry.downloaded = response.downloaded.or(entry.downloaded);
        // BEP 12: the tracker that answered goes to the front of its tier.
        if let Some(tier) = self.tiers.iter_mut().find(|t| t.contains(&id)) {
            tier.retain(|&other| other != id);
            tier.insert(0, id);
        }
    }

    /// Records a failed announce and schedules the retry.
    pub fn on_failure(&mut self, id: TrackerId, now: Instant, error: &TrackerError) {
        let delay = self.retry_delay(self.entries[id.0].fails + 1);
        let entry = &mut self.entries[id.0];
        entry.fails += 1;
        entry.working = false;
        entry.updating = false;
        entry.last_error = Some(error.to_string());
        entry.next_announce = now + delay;
    }

    /// `min + fails^2 * min * backoff%`, at most the maximum.
    pub fn retry_delay(&self, fails: u32) -> Duration {
        let c = &self.config;
        let growth = f64::from(fails).powi(2) * f64::from(c.backoff_percent) / 100.0;
        (c.min_retry_delay + c.min_retry_delay.mul_f64(growth)).min(c.max_retry_delay)
    }

    /// Tells every tracker the download is complete, now.
    pub fn queue_completed(&mut self, now: Instant) {
        for entry in self.entries.iter_mut().filter(|e| e.start_sent) {
            entry.complete_pending = true;
            if !entry.updating {
                entry.next_announce = now;
            }
        }
    }

    /// Makes every tracker due now, ignoring minimum intervals.
    pub fn force_reannounce(&mut self, now: Instant) {
        for entry in self.entries.iter_mut().filter(|e| !e.updating) {
            entry.next_announce = now;
            entry.min_announce = now;
        }
    }

    /// Trackers that were told we started, and so should be told we stopped.
    pub fn stop_targets(&self) -> Vec<TrackerId> {
        (0..self.entries.len())
            .map(TrackerId)
            .filter(|&id| self.state(id).start_sent)
            .collect()
    }
}

#[cfg(test)]
mod tests;
