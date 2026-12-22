# Milestone 5: trackers (awaiting review)

Done: `arivi-protocol::tracker`: URLs, HTTP and HTTPS clients (own HTTP/1.1 parser, TLS via rustls), UDP client, announce and scrape, `TrackerList` (tiers, backoff, events), `Announcer` task, fuzz target, an interoperability script against a real tracker, and a CI job for it.

## Evidence

| Check | Result |
|---|---|
| Unit and property tests | 84 unit tests, 11 property tests (parsers never panic, compact peers and chunked encoding round-trip, URLs are idempotent and safe) |
| Policy on a virtual clock | 11 announcer tests: intervals, 5-minute floor, tier fallback and recovery with the exact backoff times (0, 17.5, 72.5, 190 s), completed, stopped with timeout, reannounce, scrape, drop |
| HTTP client against local servers | 12 tests: exact request bytes, chunked, until-close, failure reasons, status codes, redirects and loops, size limits, truncated or garbage responses, timeouts, private-address refusal, reserved query refusal, scrape, 50 at once |
| HTTPS | 4 tests with a real handshake: trusted certificate works; untrusted, wrong-name and plain-HTTP-to-TLS-port are refused |
| UDP client | 10 tests: exact bytes of each packet, resends with a reused transaction id, bounded time, tracker errors, garbage and spoofed replies ignored, malformed answers, IPv6, 40 at once |
| **Real tracker** (`bittorrent-tracker` 11.2.3) | full conversation over HTTP and UDP: announce, peers both ways, seeder and leecher counts, scrape, completed, stopped. It found one tracker bug (scrape keys) and one behaviour (returns the announcer to itself); see ADR 0006 |
| AddressSanitizer + LeakSanitizer fuzzing | URL, announce and scrape parsers, HTTP head, chunked and UDP packets: 4.3 million runs in the last session plus an earlier one, corpus of 3,648; invariants asserted; no findings |
| MemorySanitizer replay | all 3,648 inputs; no findings |
| Allocations | parse 200 compact peers: 5 (was 17 before reserving capacity); UDP parse of 50: 2 (was 10); building an announce query: 7; selecting among 50 trackers when idle: 0; UDP request: 0 |

## Performance (single-CPU container)

| | |
|---|---|
| Parse an announce response, 200 peers, compact / dictionary form | 3.5 µs / 17.7 µs |
| Build an HTTP announce query | 0.95 µs |
| Parse a tracker URL | 111 ns |
| Parse an HTTP response head | 213 ns |
| Decode a chunked body of 1.2 KB | 147 ns |
| Parse a UDP announce reply, 50 peers | 0.9 µs |
| Encode a UDP announce request | 2.5 ns |
| `select` among 50 trackers in 10 tiers | 10 ns |

Network latency, not CPU, decides how long an announce takes.

## Open

- TLS with `ring` on Windows MSVC is expected to build with no extra tools, but unverified until CI runs there.
- Proxies, interface binding, native certificate roots and gzip responses are not done.
- The announce `ip`/`ipv4`/`ipv6` parameters are not sent.
