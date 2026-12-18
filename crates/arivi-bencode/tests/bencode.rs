//! Public behaviour of the Bencode crate.

use arivi_bencode::{ErrorKind, Limits, Value, encode, parse, parse_prefix, parse_with};
use proptest::prelude::*;

#[test]
fn reads_every_type_without_copying() -> Result<(), arivi_bencode::Error> {
    let input = b"d1:ai-7e1:bl4:spamlee1:cdee";
    let doc = parse(input)?;
    let root = doc.root();
    assert_eq!(root.get(b"a").and_then(|v| v.as_int()), Some(-7));
    let first = root
        .get(b"b")
        .and_then(|v| v.list())
        .and_then(|mut l| l.next());
    let spam = first.and_then(|v| v.as_bytes());
    assert_eq!(spam, Some(&b"spam"[..]));
    assert!(spam.is_some_and(|s| input.as_ptr_range().contains(&s.as_ptr())));
    assert_eq!(root.get(b"c").map(|v| v.raw()), Some(&b"de"[..]));
    assert_eq!(root.raw(), input);
    let c = root.get(b"c").ok_or(arivi_bencode::Error {
        kind: ErrorKind::MissingValue,
        offset: 0,
    })?;
    assert_eq!(&input[c.range()], c.raw());
    Ok(())
}

#[test]
fn integer_limits() {
    for n in [0, -1, i64::MAX, i64::MIN] {
        let text = format!("i{n}e");
        assert_eq!(
            parse(text.as_bytes()).map(|d| d.root().as_int()),
            Ok(Some(n))
        );
    }
}

#[test]
fn rejects_malformed_input() {
    use ErrorKind::*;
    let cases: &[(&str, ErrorKind)] = &[
        ("", UnexpectedEof),
        ("i1", UnexpectedEof),
        ("i-", UnexpectedEof),
        ("ie", InvalidNumber),
        ("i-0e", InvalidNumber),
        ("i03e", InvalidNumber),
        ("03:abc", InvalidNumber),
        ("i1.5e", UnexpectedByte),
        ("i9223372036854775808e", Overflow),
        ("i-9223372036854775809e", Overflow),
        ("99999999999999999999:", Overflow),
        ("5:abc", UnexpectedEof),
        ("l", UnexpectedEof),
        ("e", UnexpectedByte),
        ("di1ei2ee", NonStringKey),
        ("d1:ae", MissingValue),
        ("d1:ai1e1:ai2ee", DuplicateKey),
        ("d1:bi1e1:ai2e1:bi3ee", DuplicateKey),
        ("i1ei2e", TrailingData),
    ];
    for &(input, kind) in cases {
        let got = parse(input.as_bytes()).map(|_| ()).map_err(|e| e.kind);
        assert_eq!(got, Err(kind), "input {input:?}");
    }
}

#[test]
fn accepts_unsorted_keys_and_keeps_their_bytes() -> Result<(), arivi_bencode::Error> {
    let input = b"d1:bi1e1:ai2ee";
    let doc = parse(input)?;
    assert_eq!(doc.root().raw(), input);
    assert_eq!(encode(&doc.root().to_value()), b"d1:ai2e1:bi1ee");
    Ok(())
}

#[test]
fn enforces_limits() {
    let deep = [vec![b'l'; 100_000], vec![b'e'; 100_000]].concat();
    assert_eq!(
        parse(&deep).map(|_| ()).map_err(|e| e.kind),
        Err(ErrorKind::TooDeep)
    );
    let huge = Limits {
        max_depth: usize::MAX,
        max_nodes: usize::MAX,
    };
    assert!(parse_with(&deep, huge).is_err());
    let few = Limits {
        max_nodes: 2,
        ..Limits::default()
    };
    let got = parse_with(b"li1ei2ee", few).map(|_| ()).map_err(|e| e.kind);
    assert_eq!(got, Err(ErrorKind::TooManyNodes));
}

#[test]
fn prefix_reports_bytes_used() {
    let got = parse_prefix(b"deRAW", Limits::default()).map(|(_, used)| used);
    assert_eq!(got, Ok(2));
}

fn values() -> impl Strategy<Value = Value> {
    let leaf = prop_oneof![
        any::<i64>().prop_map(Value::Int),
        any::<Vec<u8>>().prop_map(Value::Bytes),
    ];
    leaf.prop_recursive(5, 64, 8, |inner| {
        prop_oneof![
            prop::collection::vec(inner.clone(), 0..8).prop_map(Value::List),
            prop::collection::btree_map(any::<Vec<u8>>(), inner, 0..8).prop_map(Value::Dict),
        ]
    })
}

proptest! {
    #[test]
    fn round_trips(value in values()) {
        let bytes = encode(&value);
        let doc = parse(&bytes).map_err(|e| TestCaseError::fail(e.to_string()))?;
        prop_assert_eq!(doc.root().to_value(), value);
    }

    // Bytes drawn from the grammar's alphabet reach far more states than random ones.
    #[test]
    fn never_panics(input in prop_oneof![
        prop::collection::vec(any::<u8>(), 0..256),
        "[dile0-9:a-]{0,64}".prop_map(String::into_bytes),
    ]) {
        if let Ok(doc) = parse(&input) {
            let _ = doc.root().to_value();
        }
    }
}
