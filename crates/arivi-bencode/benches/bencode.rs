//! Parse and encode throughput on synthetic torrent-shaped input.

use std::collections::BTreeMap;
use std::hint::black_box;

use arivi_bencode::{Value, encode, parse};
use criterion::{Criterion, Throughput, criterion_group, criterion_main};

fn dict<const N: usize>(entries: [(&str, Value); N]) -> Value {
    Value::Dict(BTreeMap::from(
        entries.map(|(k, v)| (k.as_bytes().to_vec(), v)),
    ))
}

fn torrent(files: i64, pieces: usize) -> Value {
    let list = (0..files).map(|i| {
        let name = Value::Bytes(format!("file-{i:06}.bin").into_bytes());
        dict([("length", Value::Int(i)), ("path", Value::List(vec![name]))])
    });
    dict([(
        "info",
        dict([
            ("files", Value::List(list.collect())),
            ("pieces", Value::Bytes(vec![7; pieces * 20])),
        ]),
    )])
}

fn bench(c: &mut Criterion) {
    for (label, value) in [
        ("few_files", torrent(10, 4000)),
        ("10k_files", torrent(10_000, 4000)),
    ] {
        let bytes = encode(&value);
        let mut group = c.benchmark_group(label);
        group.throughput(Throughput::Bytes(bytes.len() as u64));
        group.bench_function("parse", |b| b.iter(|| parse(black_box(&bytes)).map(drop)));
        group.bench_function("parse_to_owned", |b| {
            b.iter(|| parse(black_box(&bytes)).map(|d| d.root().to_value()))
        });
        group.bench_function("encode", |b| b.iter(|| encode(black_box(&value))));
        group.finish();
    }
}

criterion_group!(benches, bench);
criterion_main!(benches);
