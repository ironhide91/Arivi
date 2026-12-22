//! Just enough HTTP/1.1 to read a tracker's answer: status line, a few headers, and a body
//! framed by `Content-Length`, `Transfer-Encoding: chunked` or the end of the connection.
//! Everything here is a pure function of bytes, so it can be tested and fuzzed without sockets.

use super::super::error::TrackerError;

/// Largest status line plus headers accepted.
pub const MAX_HEAD: usize = 16 * 1024;

/// The parts of the response head that matter.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Head {
    /// The status code.
    pub status: u16,
    /// How the body is framed.
    pub framing: Framing,
    /// The `Location` header, for redirects.
    pub location: Option<String>,
}

/// Where the body ends.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Framing {
    /// Exactly this many bytes.
    Length(u64),
    /// Chunked transfer encoding.
    Chunked,
    /// When the server closes the connection.
    UntilClose,
}

fn bad(what: &'static str) -> TrackerError {
    TrackerError::InvalidResponse(what)
}

/// Parses a response head from the start of `buf`.
///
/// Returns `Ok(None)` if the blank line ending the head has not arrived yet, otherwise
/// the head and how many bytes it used.
pub fn parse_head(buf: &[u8]) -> Result<Option<(Head, usize)>, TrackerError> {
    let Some(end) = buf.windows(4).position(|w| w == b"\r\n\r\n") else {
        return if buf.len() > MAX_HEAD {
            Err(TrackerError::TooLarge)
        } else {
            Ok(None)
        };
    };
    if end + 4 > MAX_HEAD {
        return Err(TrackerError::TooLarge);
    }
    let head = std::str::from_utf8(&buf[..end]).map_err(|_| bad("head is not ASCII"))?;
    let mut lines = head.split("\r\n");
    let status = parse_status(lines.next().unwrap_or(""))?;

    let (mut length, mut chunked, mut location) = (None::<u64>, false, None);
    for line in lines {
        let Some((name, value)) = line.split_once(':') else {
            return Err(bad("malformed header"));
        };
        let value = value.trim();
        match name.to_ascii_lowercase().as_str() {
            "content-length" => {
                let parsed = value
                    .bytes()
                    .all(|b| b.is_ascii_digit())
                    .then(|| value.parse::<u64>().ok())
                    .flatten();
                let parsed = parsed.ok_or(bad("invalid Content-Length"))?;
                if length.is_some_and(|l| l != parsed) {
                    return Err(bad("conflicting Content-Length headers"));
                }
                length = Some(parsed);
            }
            "transfer-encoding" => {
                // Chunked must be the final coding; anything stacked on top (gzip) we cannot undo.
                let codings: Vec<String> = value
                    .split(',')
                    .map(|c| c.trim().to_ascii_lowercase())
                    .collect();
                match codings.as_slice() {
                    [only] if only == "chunked" => chunked = true,
                    [only] if only == "identity" => {}
                    _ => return Err(TrackerError::Unsupported("transfer encoding")),
                }
            }
            "content-encoding" if !value.eq_ignore_ascii_case("identity") => {
                return Err(TrackerError::Unsupported("content encoding"));
            }
            "location" => location = Some(value.to_owned()),
            _ => {}
        }
    }
    // A message with both headers is framed by Transfer-Encoding (RFC 9112).
    let framing = match (chunked, length) {
        (true, _) => Framing::Chunked,
        (false, Some(n)) => Framing::Length(n),
        (false, None) => Framing::UntilClose,
    };
    Ok(Some((
        Head {
            status,
            framing,
            location,
        },
        end + 4,
    )))
}

fn parse_status(line: &str) -> Result<u16, TrackerError> {
    let mut parts = line.splitn(3, ' ');
    let version = parts.next().unwrap_or("");
    if !(version == "HTTP/1.1" || version == "HTTP/1.0") {
        return Err(bad("not an HTTP/1.x response"));
    }
    let code = parts.next().unwrap_or("");
    if code.len() != 3 || !code.bytes().all(|b| b.is_ascii_digit()) {
        return Err(bad("invalid status code"));
    }
    code.parse().map_err(|_| bad("invalid status code"))
}

/// Decodes a chunked body that starts at the beginning of `buf`.
///
/// `Ok(None)` means more bytes are needed; `Ok(Some(body))` means the final chunk and trailers
/// are complete. Fails when the decoded body would exceed `max`.
pub fn decode_chunked(buf: &[u8], max: usize) -> Result<Option<Vec<u8>>, TrackerError> {
    let mut body = Vec::new();
    let mut pos = 0;
    loop {
        let Some(line_end) = buf[pos..].windows(2).position(|w| w == b"\r\n") else {
            return if buf.len() - pos > 64 {
                Err(bad("chunk header too long"))
            } else {
                Ok(None)
            };
        };
        let line = std::str::from_utf8(&buf[pos..pos + line_end])
            .map_err(|_| bad("invalid chunk header"))?;
        let size_text = line.split(';').next().unwrap_or("").trim();
        if size_text.is_empty()
            || size_text.len() > 8
            || !size_text.bytes().all(|b| b.is_ascii_hexdigit())
        {
            return Err(bad("invalid chunk size"));
        }
        let size = usize::from_str_radix(size_text, 16).map_err(|_| bad("invalid chunk size"))?;
        pos += line_end + 2;
        if size == 0 {
            // Trailers end with an empty line.
            loop {
                let Some(end) = buf[pos..].windows(2).position(|w| w == b"\r\n") else {
                    return Ok(None);
                };
                pos += end + 2;
                if end == 0 {
                    return Ok(Some(body));
                }
            }
        }
        if body.len() + size > max {
            return Err(TrackerError::TooLarge);
        }
        let Some(data) = buf.get(pos..pos + size + 2) else {
            return Ok(None);
        };
        if &data[size..] != b"\r\n" {
            return Err(bad("chunk not terminated"));
        }
        body.extend_from_slice(&data[..size]);
        pos += size + 2;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn head(text: &str) -> Result<Option<(Head, usize)>, TrackerError> {
        parse_head(text.as_bytes())
    }

    #[test]
    fn content_length_response() {
        let text = "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\ncontent-length: 12\r\n\r\nbody";
        let (h, used) = head(text).expect("valid").expect("complete");
        assert_eq!((h.status, h.framing), (200, Framing::Length(12)));
        assert_eq!(&text[used..], "body");
    }

    #[test]
    fn other_framings_and_redirects() {
        let (h, _) = head("HTTP/1.0 200 OK\r\n\r\n")
            .expect("valid")
            .expect("complete");
        assert_eq!(h.framing, Framing::UntilClose);
        let (h, _) =
            head("HTTP/1.1 200 OK\r\nTransfer-Encoding: Chunked\r\nContent-Length: 5\r\n\r\n")
                .expect("valid")
                .expect("complete");
        assert_eq!(
            h.framing,
            Framing::Chunked,
            "Transfer-Encoding wins over Content-Length"
        );
        let (h, _) = head("HTTP/1.1 302 Found\r\nLocation: /other?x=1\r\n\r\n")
            .expect("valid")
            .expect("complete");
        assert_eq!((h.status, h.location.as_deref()), (302, Some("/other?x=1")));
    }

    #[test]
    fn incomplete_heads_wait() {
        assert!(
            head("HTTP/1.1 200 OK\r\nContent-Le")
                .expect("valid so far")
                .is_none()
        );
        assert!(head("").expect("empty").is_none());
        assert!(matches!(
            parse_head(&vec![b'a'; MAX_HEAD + 10]),
            Err(TrackerError::TooLarge)
        ));
    }

    #[test]
    fn rejects_bad_heads() {
        for bad in [
            "HTTP/2 200 OK\r\n\r\n",
            "ICY 200 OK\r\n\r\n",
            "HTTP/1.1 20 OK\r\n\r\n",
            "HTTP/1.1 2x0 OK\r\n\r\n",
            "HTTP/1.1 200 OK\r\nno colon\r\n\r\n",
            "HTTP/1.1 200 OK\r\nContent-Length: -1\r\n\r\n",
            "HTTP/1.1 200 OK\r\nContent-Length: 1 2\r\n\r\n",
            "HTTP/1.1 200 OK\r\nContent-Length: 5\r\nContent-Length: 6\r\n\r\n",
            "HTTP/1.1 200 OK\r\nContent-Length: 99999999999999999999999\r\n\r\n",
        ] {
            assert!(head(bad).is_err(), "{bad:?}");
        }
        for unsupported in [
            "HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\n\r\n",
            "HTTP/1.1 200 OK\r\nTransfer-Encoding: gzip, chunked\r\n\r\n",
        ] {
            assert!(
                matches!(head(unsupported), Err(TrackerError::Unsupported(_))),
                "{unsupported:?}"
            );
        }
        assert!(head("HTTP/1.1 200 OK\r\nContent-Encoding: identity\r\n\r\n").is_ok());
    }

    #[test]
    fn chunked_bodies() {
        assert_eq!(
            decode_chunked(b"5\r\nhello\r\n6;ext=1\r\n world\r\n0\r\n\r\n", 100),
            Ok(Some(b"hello world".to_vec()))
        );
        assert_eq!(decode_chunked(b"0\r\n\r\n", 10), Ok(Some(vec![])));
        assert_eq!(
            decode_chunked(b"3\r\nabc\r\n0\r\nTrailer: x\r\n\r\n", 10),
            Ok(Some(b"abc".to_vec()))
        );
        // every cut of a valid body is "need more", never an error or a wrong answer
        let whole = b"5\r\nhello\r\n6\r\n world\r\n0\r\n\r\n";
        for cut in 0..whole.len() {
            assert_eq!(decode_chunked(&whole[..cut], 100), Ok(None), "cut at {cut}");
        }
    }

    #[test]
    fn chunked_errors() {
        assert!(matches!(
            decode_chunked(b"zz\r\nabc\r\n", 100),
            Err(TrackerError::InvalidResponse(_))
        ));
        assert!(matches!(
            decode_chunked(b"3\r\nabcXX0\r\n\r\n", 100),
            Err(TrackerError::InvalidResponse(_))
        ));
        assert!(matches!(
            decode_chunked(b"\r\n", 100),
            Err(TrackerError::InvalidResponse(_))
        ));
        assert!(matches!(
            decode_chunked(b"ffffffff\r\n", 100),
            Err(TrackerError::TooLarge)
        ));
        assert!(matches!(
            decode_chunked(b"5\r\nhello\r\n5\r\nhello\r\n", 8),
            Err(TrackerError::TooLarge)
        ));
        assert!(matches!(
            decode_chunked(&[b'1'; 200], 100),
            Err(TrackerError::InvalidResponse(_))
        ));
    }
}
