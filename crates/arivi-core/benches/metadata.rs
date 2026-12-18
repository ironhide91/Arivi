//! Torrent loading speed.

use std::collections::BTreeMap;
use std::hint::black_box;

use arivi_bencode::{Value, encode};
use arivi_core::{Info, Torrent};
use criterion::{Criterion, Throughput, criterion_group, criterion_main};

fn bytes(s: &str) -> Value {
    Value::Bytes(s.as_bytes().to_vec())
}

fn dict<const N: usize>(entries: [(&str, Value); N]) -> Value {
    Value::Dict(BTreeMap::from(
        entries.map(|(k, v)| (k.as_bytes().to_vec(), v)),
    ))
}

fn torrent(files: i64) -> Vec<u8> {
    let list = (0..files).map(|i| {
        let path = Value::List(vec![
            bytes(&format!("dir-{}", i % 100)),
            bytes(&format!("file-{i:06}.bin")),
        ]);
        dict([("length", Value::Int(16_384)), ("path", path)])
    });
    let info = dict([
        ("name", bytes("root")),
        ("piece length", Value::Int(16_384)),
        ("pieces", Value::Bytes(vec![7; files as usize * 20])),
        ("files", Value::List(list.collect())),
    ]);
    encode(&dict([("announce", bytes("http://t/a")), ("info", info)]))
}

fn bench(c: &mut Criterion) {
    for files in [10, 10_000] {
        let data = torrent(files);
        let mut group = c.benchmark_group(format!("{files}_files"));
        group.throughput(Throughput::Bytes(data.len() as u64));
        group.bench_function("bencode_only", |b| {
            b.iter(|| arivi_bencode::parse(black_box(&data)).map(drop))
        });
        group.bench_function("torrent_from_bytes", |b| {
            b.iter(|| Torrent::from_bytes(black_box(&data)))
        });
        let raw = Torrent::from_bytes(&data)
            .expect("valid")
            .info()
            .raw()
            .to_vec();
        group.bench_function("info_from_bytes", |b| {
            b.iter(|| Info::from_bytes(black_box(&raw)))
        });
        group.finish();
    }
}

criterion_group!(benches, bench);
criterion_main!(benches);
