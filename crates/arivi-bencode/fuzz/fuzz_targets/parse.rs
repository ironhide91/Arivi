#![no_main]
#![forbid(unsafe_code)]

use libfuzzer_sys::fuzz_target;

fuzz_target!(|data: &[u8]| {
    if let Ok(doc) = arivi_bencode::parse(data) {
        let value = doc.root().to_value();
        let encoded = arivi_bencode::encode(&value);
        let again = arivi_bencode::parse(&encoded).map(|d| d.root().to_value());
        assert_eq!(again, Ok(value));
    }
});
