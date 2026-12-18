//! Percent-encoding as used in magnet URIs.

/// Decodes `%XX` sequences; `+` becomes a space. `None` on a malformed sequence.
/// Bytes that are not valid UTF-8 are replaced.
pub(super) fn decode(text: &str) -> Option<String> {
    let bytes = text.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        match bytes[i] {
            b'%' => {
                let pair = bytes.get(i + 1..i + 3)?;
                let high = char::from(pair[0]).to_digit(16)?;
                let low = char::from(pair[1]).to_digit(16)?;
                out.push((high * 16 + low) as u8);
                i += 3;
            }
            b'+' => {
                out.push(b' ');
                i += 1;
            }
            byte => {
                out.push(byte);
                i += 1;
            }
        }
    }
    Some(String::from_utf8_lossy(&out).into_owned())
}

/// Encodes everything except the unreserved characters `A-Z a-z 0-9 - . _ ~`.
pub(super) fn encode(text: &str, out: &mut String) {
    use std::fmt::Write;
    for &byte in text.as_bytes() {
        if byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'.' | b'_' | b'~') {
            out.push(char::from(byte));
        } else {
            // Writing to a String cannot fail.
            let _ = write!(out, "%{byte:02X}");
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn decodes() {
        assert_eq!(decode("a%20b+c%C3%A9").as_deref(), Some("a b cé"));
        assert_eq!(decode("%zz"), None);
        assert_eq!(decode("%4"), None);
        assert_eq!(decode("%ff").as_deref(), Some("\u{fffd}"));
    }

    #[test]
    fn encodes() {
        let mut out = String::new();
        encode("a b+é/~", &mut out);
        assert_eq!(out, "a%20b%2B%C3%A9%2F~");
    }
}
