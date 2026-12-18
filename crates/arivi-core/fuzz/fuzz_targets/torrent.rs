#![no_main]
#![forbid(unsafe_code)]

mod body;

libfuzzer_sys::fuzz_target!(|data: &[u8]| body::check(data));
