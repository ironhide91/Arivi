# BEP matrix

Nothing is implemented or interoperability-tested yet.

| BEP | Topic | Status | Note |
|---|---|---|---|
| 3 | Protocol | Partial | Bencode (M1), metadata (M2), handshake, messages and peer state machine (M4); networking M6; tested against an independent reference, not yet a real peer |
| 5 | DHT | Partial | `port` message and handshake bit (M4); the DHT itself is M9 |
| 6 | Fast extension | Supported (not yet tested with a peer) | All five messages, negotiation, allowed-fast set matching the BEP's example, reject and choke semantics (M4) |
| 7 | IPv6 tracker | Proposed M5 | Added to your list |
| 9 | Metadata exchange, magnet basics | Partial | Magnet parsing done (M2); exchange is M9 |
| 10 | Extension protocol | Partial | Handshake bit and message framing (M4); extension handshake is M9 |
| 11 | Peer exchange | Proposed M9 | Added |
| 12 | Multitracker | Partial | `announce-list` tiers parsed (M2); announcing is M5 |
| 14 | Local discovery | Proposed M9 | Added |
| 15 | UDP tracker | Planned M5 | |
| 17 | HTTP seeding | Proposed: not supported | libtorrent 2.0 removed it in favour of BEP 19 |
| 19 | Web seeds | Proposed M12 | Added |
| 20 | Peer ID convention | Supported | Azureus-style ids built and parsed (M4) |
| 23 | Compact peers | Planned M5 | |
| 27 | Private torrents | Partial | Flag parsed (M2); enforcement later |
| 29 | uTP | Planned M12 | |
| 30 | Merkle torrents | Proposed: not supported | Superseded in practice by BEP 52 |
| 32 | IPv6 DHT | Planned M9 | |
| 33 | DHT scrapes | Planned M12 | |
| 42 | DHT security | Planned M9 | |
| 47 | Padding files | Supported | Parsed (M2); virtual in storage: zeros on read, dropped on write (M3) |
| 48 | Tracker scrape | Proposed M5 | Added |
| 52 | BitTorrent v2 | Planned M12 | |
| 53 | Magnet file selection | Partial | `so` parsed and stored as ranges (M2) |
