# ADR 0001: initial decisions (proposed)

| Problem | Decision | Alternative | Consequence |
|---|---|---|---|
| Shared torrent state | One owning task per torrent | `Arc<Mutex<_>>` graph; one thread like libtorrent | No lock ordering; needs message design; one swarm's scheduling uses one core |
| Disk I/O | Dedicated threads, positional I/O | `tokio::fs`; mmap (needs unsafe) | Explicit queue depth; we write the job system |
| Toolchain | Pin 1.97.1 | Float on stable | Reproducible; bump deliberately, GPUI tracks latest stable |
| Headless builds | `gui` feature, default on | Always link GPUI | Faster CI; two configurations to test |

## Open questions

1. **License.** MIT OR Apache-2.0 is the usual Rust choice. libtorrent is BSD-3-Clause; closely ported code needs its notice.
2. **Windows console.** For one `.exe` serving GUI and CLI, a console-subsystem binary with the `consoleAllocationPolicy: detached` manifest avoids a console window from Explorer, but only on Windows 11 24H2 or later. Older versions show one unless we add a dependency with a safe API to handle it.
3. **Platforms.** Which operating system comes first?
4. **TLS** for HTTPS trackers (decide at Milestone 5).
