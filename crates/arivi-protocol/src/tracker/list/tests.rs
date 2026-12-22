use proptest::prelude::*;

use super::*;

fn secs(n: u64) -> Duration {
    Duration::from_secs(n)
}

fn tiers(spec: &[&[&str]]) -> Vec<Vec<String>> {
    spec.iter()
        .map(|t| t.iter().map(|u| (*u).to_owned()).collect())
        .collect()
}

fn ok(interval: u64) -> AnnounceResponse {
    AnnounceResponse {
        interval: secs(interval),
        ..AnnounceResponse::default()
    }
}

fn err() -> TrackerError {
    TrackerError::Timeout
}

fn ids(selection: Selection) -> Vec<usize> {
    match selection {
        Selection::Announce(ids) => ids.into_iter().map(|id| id.0).collect(),
        other => panic!("expected an announce, got {other:?}"),
    }
}

const A: &str = "http://a.example/announce";
const B: &str = "http://b.example/announce";
const C: &str = "udp://c.example:80/announce";

#[test]
fn first_announce_goes_to_the_first_tracker_only() {
    let now = Instant::now();
    let list = TrackerList::new(&tiers(&[&[A, B], &[C]]), ListConfig::default(), now);
    assert_eq!(ids(list.select(now)), [0]);
    assert_eq!(list.event_for(TrackerId(0)), AnnounceEvent::Started);
}

#[test]
fn rejects_bad_and_duplicate_urls() {
    let now = Instant::now();
    let list = TrackerList::new(
        &tiers(&[&[A, "ftp://x/y", A], &["garbage"]]),
        ListConfig::default(),
        now,
    );
    assert_eq!(list.tiers().len(), 1);
    assert_eq!(list.tiers()[0].len(), 1);
    assert_eq!(list.rejected().len(), 2);
    assert!(
        TrackerList::new::<String>(&[], ListConfig::default(), now).select(now) == Selection::Idle
    );
}

#[test]
fn a_working_tracker_is_asked_again_after_its_interval() {
    let now = Instant::now();
    let mut list = TrackerList::new(&tiers(&[&[A]]), ListConfig::default(), now);
    list.begin(TrackerId(0));
    assert_eq!(
        list.select(now),
        Selection::Idle,
        "an announce in flight is not repeated; its result decides what is next"
    );
    list.on_success(TrackerId(0), AnnounceEvent::Started, now, &ok(1800));
    assert_eq!(list.select(now), Selection::Wait(now + secs(1800)));
    assert_eq!(
        list.select(now + secs(1799)),
        Selection::Wait(now + secs(1800))
    );
    assert_eq!(ids(list.select(now + secs(1800))), [0]);
    assert_eq!(list.event_for(TrackerId(0)), AnnounceEvent::None);
}

#[test]
fn intervals_have_a_floor_and_respect_min_interval() {
    let now = Instant::now();
    let mut list = TrackerList::new(&tiers(&[&[A]]), ListConfig::default(), now);
    list.on_success(TrackerId(0), AnnounceEvent::Started, now, &ok(10));
    assert_eq!(
        list.select(now),
        Selection::Wait(now + secs(300)),
        "libtorrent's five-minute floor"
    );
    let mut response = ok(60);
    response.min_interval = Some(secs(900));
    list.on_success(TrackerId(0), AnnounceEvent::None, now, &response);
    assert_eq!(
        list.select(now),
        Selection::Wait(now + secs(900)),
        "never sooner than min interval"
    );
}

#[test]
fn failure_falls_through_to_the_next_tracker_at_once_and_the_winner_moves_up() {
    let now = Instant::now();
    let mut list = TrackerList::new(&tiers(&[&[A, B]]), ListConfig::default(), now);
    list.begin(TrackerId(0));
    list.on_failure(TrackerId(0), now, &err());
    assert_eq!(
        ids(list.select(now)),
        [1],
        "A is backing off, B is tried immediately"
    );
    list.begin(TrackerId(1));
    list.on_success(TrackerId(1), AnnounceEvent::Started, now, &ok(1800));
    assert_eq!(
        list.tiers()[0],
        [TrackerId(1), TrackerId(0)],
        "B moved to the front"
    );
    // A's retry delay passes, but B works, so A is left alone
    assert!(matches!(list.select(now + secs(100)), Selection::Wait(_)));
}

#[test]
fn retry_delays_grow_and_are_capped() {
    let list = TrackerList::new(&tiers(&[&[A]]), ListConfig::default(), Instant::now());
    let delays: Vec<f64> = (1..=3).map(|n| list.retry_delay(n).as_secs_f64()).collect();
    assert_eq!(delays, [17.5, 55.0, 117.5]);
    assert_eq!(list.retry_delay(100), secs(3600));
    let now = Instant::now();
    let mut list = TrackerList::new(&tiers(&[&[A]]), ListConfig::default(), now);
    list.on_failure(TrackerId(0), now, &err());
    assert_eq!(
        list.select(now),
        Selection::Wait(now + Duration::from_millis(17_500))
    );
    assert_eq!(list.state(TrackerId(0)).fails(), 1);
    assert!(list.state(TrackerId(0)).last_error().is_some());
    list.on_success(TrackerId(0), AnnounceEvent::Started, now, &ok(1800));
    assert_eq!(
        list.state(TrackerId(0)).fails(),
        0,
        "success resets the count"
    );
}

#[test]
fn lower_tiers_are_used_only_when_upper_tiers_fail() {
    let now = Instant::now();
    let mut list = TrackerList::new(&tiers(&[&[A], &[C]]), ListConfig::default(), now);
    list.on_success(TrackerId(0), AnnounceEvent::Started, now, &ok(1800));
    assert!(
        matches!(list.select(now + secs(10)), Selection::Wait(_)),
        "tier 1 works: tier 2 is not touched"
    );
    // tier 1 starts failing: tier 2 takes over
    list.on_failure(TrackerId(0), now + secs(1800), &err());
    assert_eq!(ids(list.select(now + secs(1800))), [1]);
    list.on_success(
        TrackerId(1),
        AnnounceEvent::Started,
        now + secs(1800),
        &ok(1800),
    );
    // and when tier 1's retry comes due it is preferred again
    let later = now + secs(1800) + Duration::from_millis(17_500);
    assert_eq!(ids(list.select(later)), [0]);
}

#[test]
fn announce_to_all_tiers_and_all_trackers() {
    let now = Instant::now();
    let all_tiers = ListConfig {
        announce_to_all_tiers: true,
        ..ListConfig::default()
    };
    let list = TrackerList::new(&tiers(&[&[A, B], &[C]]), all_tiers, now);
    assert_eq!(ids(list.select(now)), [0, 2]);
    let all_trackers = ListConfig {
        announce_to_all_trackers: true,
        ..ListConfig::default()
    };
    let list = TrackerList::new(&tiers(&[&[A, B], &[C]]), all_trackers, now);
    assert_eq!(
        ids(list.select(now)),
        [0, 1],
        "every tracker of the first tier, but not the second tier"
    );
    let both = ListConfig {
        announce_to_all_tiers: true,
        announce_to_all_trackers: true,
        ..ListConfig::default()
    };
    assert_eq!(
        ids(TrackerList::new(&tiers(&[&[A, B], &[C]]), both, now).select(now)),
        [0, 1, 2]
    );
}

#[test]
fn completion_is_announced_promptly_once() {
    let now = Instant::now();
    let mut list = TrackerList::new(&tiers(&[&[A]]), ListConfig::default(), now);
    list.on_success(TrackerId(0), AnnounceEvent::Started, now, &ok(1800));
    list.queue_completed(now + secs(5));
    assert_eq!(list.event_for(TrackerId(0)), AnnounceEvent::Completed);
    assert_eq!(
        ids(list.select(now + secs(5))),
        [0],
        "no waiting for the interval"
    );
    list.on_success(
        TrackerId(0),
        AnnounceEvent::Completed,
        now + secs(5),
        &ok(1800),
    );
    assert_eq!(list.event_for(TrackerId(0)), AnnounceEvent::None);
    assert!(matches!(list.select(now + secs(6)), Selection::Wait(_)));
}

#[test]
fn completion_queued_during_an_announce_is_not_lost() {
    let now = Instant::now();
    let mut list = TrackerList::new(&tiers(&[&[A]]), ListConfig::default(), now);
    list.on_success(TrackerId(0), AnnounceEvent::Started, now, &ok(1800));
    list.begin(TrackerId(0));
    list.queue_completed(now);
    // the in-flight announce carried no completed event, so the next one must
    list.on_success(TrackerId(0), AnnounceEvent::None, now, &ok(1800));
    assert_eq!(ids(list.select(now)), [0]);
    assert_eq!(list.event_for(TrackerId(0)), AnnounceEvent::Completed);
}

#[test]
fn forcing_ignores_intervals() {
    let now = Instant::now();
    let mut list = TrackerList::new(&tiers(&[&[A]]), ListConfig::default(), now);
    let mut response = ok(1800);
    response.min_interval = Some(secs(900));
    list.on_success(TrackerId(0), AnnounceEvent::Started, now, &response);
    assert!(matches!(list.select(now + secs(60)), Selection::Wait(_)));
    list.force_reannounce(now + secs(60));
    assert_eq!(ids(list.select(now + secs(60))), [0]);
}

#[test]
fn stop_goes_only_to_trackers_that_were_told_we_started() {
    let now = Instant::now();
    let mut list = TrackerList::new(&tiers(&[&[A], &[B]]), ListConfig::default(), now);
    assert!(list.stop_targets().is_empty());
    list.on_success(TrackerId(0), AnnounceEvent::Started, now, &ok(1800));
    assert_eq!(list.stop_targets(), [TrackerId(0)]);
}

#[test]
fn tracker_id_and_counts_are_remembered() {
    let now = Instant::now();
    let mut list = TrackerList::new(&tiers(&[&[A]]), ListConfig::default(), now);
    let response = AnnounceResponse {
        tracker_id: Some("xyz".into()),
        seeders: Some(4),
        leechers: Some(1),
        downloaded: Some(9),
        ..ok(1800)
    };
    list.on_success(TrackerId(0), AnnounceEvent::Started, now, &response);
    list.on_success(TrackerId(0), AnnounceEvent::None, now, &ok(1800));
    let s = list.state(TrackerId(0));
    assert_eq!(
        (s.tracker_id(), s.seeders(), s.leechers(), s.downloaded()),
        (Some("xyz"), Some(4), Some(1), Some(9))
    );
}

#[derive(Debug, Clone)]
enum Step {
    Advance(u64),
    Complete,
    Force,
    Round { succeed: Vec<bool> },
}

proptest! {
    /// Whatever happens, the list never asks for an announce that is not due, never
    /// announces to a tracker that is already busy, and never loses a tracker.
    #[test]
    fn selection_is_always_sane(
        shape in prop::collection::vec(1usize..4, 1..4),
        all_tiers in any::<bool>(),
        all_trackers in any::<bool>(),
        steps in prop::collection::vec(prop_oneof![
            (0u64..4000).prop_map(Step::Advance),
            Just(Step::Complete),
            Just(Step::Force),
            prop::collection::vec(any::<bool>(), 1..6).prop_map(|succeed| Step::Round { succeed }),
        ], 1..60),
    ) {
        let mut n = 0;
        let spec: Vec<Vec<String>> = shape.iter().map(|&k| (0..k).map(|_| { n += 1; format!("http://t{n}.example/announce") }).collect()).collect();
        let config = ListConfig { announce_to_all_tiers: all_tiers, announce_to_all_trackers: all_trackers, ..ListConfig::default() };
        let mut now = Instant::now();
        let mut list = TrackerList::new(&spec, config, now);
        for step in steps {
            match step {
                Step::Advance(s) => now += secs(s),
                Step::Complete => list.queue_completed(now),
                Step::Force => list.force_reannounce(now),
                Step::Round { succeed } => {
                    if let Selection::Announce(chosen) = list.select(now) {
                        prop_assert!(!chosen.is_empty());
                        let unique: std::collections::HashSet<_> = chosen.iter().collect();
                        prop_assert_eq!(unique.len(), chosen.len());
                        for (i, id) in chosen.iter().enumerate() {
                            let state = list.state(*id);
                            prop_assert!(!state.is_updating() && state.next_announce() <= now);
                            let event = list.event_for(*id);
                            list.begin(*id);
                            if succeed[i % succeed.len()] {
                                list.on_success(*id, event, now, &ok(1800));
                            } else {
                                list.on_failure(*id, now, &err());
                            }
                        }
                    }
                }
            }
            let total: usize = list.tiers().iter().map(Vec::len).sum();
            prop_assert_eq!(total, n);
        }
    }
}
