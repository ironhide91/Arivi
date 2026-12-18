//! Counts heap allocations of each operation with a counting allocator.
//! One test only: the counters are process-wide.

#![forbid(unsafe_code)]

use std::collections::BTreeMap;
use std::hint::black_box;

use arivi_bencode::{Value, encode, parse};

#[global_allocator]
static ALLOC: dhat::Alloc = dhat::Alloc;

fn dict<const N: usize>(entries: [(&str, Value); N]) -> Value {
    Value::Dict(BTreeMap::from(
        entries.map(|(k, v)| (k.as_bytes().to_vec(), v)),
    ))
}

fn torrent(files: i64) -> Vec<u8> {
    let list = (0..files).map(|i| {
        let name = Value::Bytes(format!("file-{i:06}.bin").into_bytes());
        dict([("length", Value::Int(i)), ("path", Value::List(vec![name]))])
    });
    let info = dict([
        ("files", Value::List(list.collect())),
        ("pieces", Value::Bytes(vec![7; 80_000])),
    ]);
    encode(&dict([("info", info)]))
}

/// Allocations (blocks, bytes) made by `f`, and the peak bytes alive during it.
fn measure<R>(f: impl FnOnce() -> R) -> (u64, u64, usize) {
    let before = dhat::HeapStats::get();
    drop(black_box(f()));
    let after = dhat::HeapStats::get();
    (
        after.total_blocks - before.total_blocks,
        after.total_bytes - before.total_bytes,
        after.max_bytes,
    )
}

#[test]
fn allocation_counts() {
    let _profiler = dhat::Profiler::builder().testing().build();
    let mut report = String::new();
    for files in [10, 10_000] {
        let bytes = torrent(files);
        let nodes = {
            let doc = parse(&bytes).expect("valid");
            let mut count = 0;
            let mut stack = vec![doc.root()];
            while let Some(v) = stack.pop() {
                count += 1;
                stack.extend(v.list().into_iter().flatten());
                stack.extend(v.entries().into_iter().flatten().flat_map(|(_, v)| [v]));
            }
            count
        };
        let (blocks, total, _) = measure(|| parse(black_box(&bytes)).map(drop));
        let (o_blocks, o_total, _) =
            measure(|| parse(black_box(&bytes)).map(|d| d.root().to_value()));
        let value = parse(&bytes).expect("valid").root().to_value();
        let (e_blocks, e_total, _) = measure(|| encode(black_box(&value)));
        report += &format!(
            "files={files} input={}B values~{nodes}: parse {blocks} allocs/{total}B | to_value {o_blocks}/{o_total}B | encode {e_blocks}/{e_total}B\n",
            bytes.len()
        );
        // Borrowed parsing grows one Vec of nodes, plus a small stack: logarithmic, not per value.
        assert!(blocks <= 64, "parse made {blocks} allocations");
    }
    println!("{report}");

    // Small, shallow input: the nodes Vec and the parse stack only.
    let (blocks, _, _) = measure(|| parse(black_box(b"d1:ai1e1:bl1:xee")).map(drop));
    println!("tiny document: {blocks} allocations");
    assert!(blocks <= 4);
}
