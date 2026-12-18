# ADR 0003: torrent metadata and magnet links

A `.torrent` decides where files are written, so how paths are handled is a security decision.

**Sanitise, do not reject (as libtorrent does).** Each path component is cleaned: `/`, `\`, NUL and invisible text-direction characters are dropped; control characters and invalid UTF-8 become `_`; `.`/`..`/empty components become `_`; names over 240 bytes are shortened keeping the extension. Rejecting would be simpler, but libtorrent accepts these torrents and other clients lay them out the same way. The info hash is unaffected, because it covers the original bytes.
**Duplicates are renamed** (`bar.txt`, `bar.1.txt`), and a file that is also a directory is renamed too. Padding files are never written and are exempt.
**Platform rules are not in core.** Windows reserved names (`CON`, `NUL`), `<>:"|?*`, trailing dots and spaces, and case-insensitive collisions are for the storage layer (Milestone 3), where the real file system is known. This matters on Windows.
**`Info` keeps the raw bytes** and refers to piece hashes by offset into them. A struct cannot safely borrow from its own buffer, and copying 20 bytes per piece would duplicate up to 40 MB. The raw bytes are also what metadata exchange (BEP 9) must serve.
**Versions.** Pure v2 torrents are rejected with a clear error. Hybrid torrents load through their v1 half; the v2 half is not checked. Both change in Milestone 12.
**Symlinks** are parsed (zero length, target stored in the same namespace as file paths) but targets are not validated. Storage must not create links until they are.
**Trackers and web seeds** are kept as trimmed strings; URL validation comes with the tracker code.
**Magnet links** are lenient like libtorrent: bad optional parameters are ignored, only the info hash is an error. Unlike libtorrent, `so` ranges are stored as ranges, so `so=0-4294967295` costs nothing.

**Differences from libtorrent** (see `VERDICTS` in `crates/arivi-core/tests/torrent.rs`): v2-only torrents are rejected; `duplicate_files2` (libtorrent gives up on many duplicates) is accepted and renamed; two torrents with a broken v2 half are accepted.
