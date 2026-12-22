# BEP matrix

Nothing is implemented or interoperability-tested yet.

| BEP | Topic | Status | Note |
|---|---|---|---|
| 3 | Protocol | Partial | Bencode (M1), metadata (M2), handshake, messages and peer state machine (M4), HTTP tracker (M5); peer networking M6; tested against references, not yet a real peer |
| 5 | DHT | Partial | `port` message and handshake bit (M4); the DHT itself is M9 |
| 6 | Fast extension | Supported (not yet tested with a peer) | All five messages, negotiation, allowed-fast set matching the BEP's example, reject and choke semantics (M4) |
| 7 | IPv6 tracker | Partial | `peers6` parsed, IPv6 tracker addresses and UDP IPv6 peers (M5); the `ipv4`/`ipv6` announce parameters are not sent |
| 9 | Metadata exchange, magnet basics | Partial | Magnet parsing done (M2); exchange is M9 |
| 10 | Extension protocol | Partial | Handshake bit and message framing (M4); extension handshake is M9 |
| 11 | Peer exchange | Proposed M9 | Added |
| 12 | Multitracker | Supported | Tiers, promotion of the answering tracker, fallback and retries (M5), tested with a virtual clock |
| 14 | Local discovery | Proposed M9 | Added |
| 15 | UDP tracker | Supported | Announce and scrape, resends, source and transaction checks (M5); tested with a real tracker |
| 17 | HTTP seeding | Proposed: not supported | libtorrent 2.0 removed it in favour of BEP 19 |
| 19 | Web seeds | Proposed M12 | Added |
| 20 | Peer ID convention | Supported | Azureus-style ids built and parsed (M4) |
| 23 | Compact peers | Supported | Compact and dictionary forms, IPv4 and IPv6 (M5) |
| 27 | Private torrents | Partial | Flag parsed (M2); enforcement later |
| 29 | uTP | Planned M12 | |
| 30 | Merkle torrents | Proposed: not supported | Superseded in practice by BEP 52 |
| 32 | IPv6 DHT | Planned M9 | |
| 33 | DHT scrapes | Planned M12 | |
| 42 | DHT security | Planned M9 | |
| 47 | Padding files | Supported | Parsed (M2); virtual in storage: zeros on read, dropped on write (M3) |
| 48 | Tracker scrape | Supported | HTTP via the `announce` to `scrape` rule, and UDP (M5) |
| 52 | BitTorrent v2 | Planned M12 | |
| 53 | Magnet file selection | Partial | `so` parsed and stored as ranges (M2) |
