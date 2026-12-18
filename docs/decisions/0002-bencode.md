# ADR 0002: Bencode representation

**Decision.** Parse iteratively into one flat `Vec` of nodes that borrows the input, as libtorrent's `bdecode` does. An owned `Value` tree is used for building and encoding.

**Alternative.** A recursive `enum Value<'a>`: simpler, but allocates per container, recurses on untrusted input and loses each value's raw bytes unless stored separately.

**Strictness.** Rejected: leading zeros, `-0`, duplicate keys, and (in `parse`) trailing data. Accepted: unsorted keys, because the info hash uses the original bytes. libtorrent is more lenient about duplicate keys.

**Consequences.** Dictionary lookup is O(n). A node is larger than libtorrent's 8-byte token. Torrent loading (Milestone 2) must use `parse_prefix` to tolerate trailing newlines.
