#![no_main]
#![forbid(unsafe_code)]

mod tracker_body;

libfuzzer_sys::fuzz_target!(|data: &[u8]| tracker_body::check(data));
