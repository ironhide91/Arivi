#![no_main]
#![forbid(unsafe_code)]

mod wire_body;

libfuzzer_sys::fuzz_target!(|data: &[u8]| wire_body::check(data));
