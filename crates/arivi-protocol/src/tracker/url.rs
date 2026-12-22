//! Tracker URLs.

use std::fmt;

use super::error::TrackerError;

/// How to talk to a tracker.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum Scheme {
    /// Plain HTTP (BEP 3).
    Http,
    /// HTTP over TLS.
    Https,
    /// The UDP tracker protocol (BEP 15).
    Udp,
}

/// A validated tracker URL.
///
/// Parsing is deliberately strict: the URL ends up inside an HTTP request line, so
/// anything that could break out of it (spaces, control characters, non-ASCII) is refused.
#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub struct TrackerUrl {
    scheme: Scheme,
    host: String,
    port: u16,
    path_and_query: String,
    text: String,
}

impl TrackerUrl {
    /// Parses `http://`, `https://` and `udp://` URLs. UDP needs an explicit port.
    pub fn parse(input: &str) -> Result<Self, TrackerError> {
        let text = input.trim();
        let (scheme, rest) = split_scheme(text).ok_or(TrackerError::InvalidUrl(
            "scheme must be http, https or udp",
        ))?;
        if !rest.bytes().all(|b| (0x21..=0x7e).contains(&b)) {
            return Err(TrackerError::InvalidUrl(
                "contains spaces, control or non-ASCII characters",
            ));
        }
        let rest = rest.split('#').next().unwrap_or("");
        let end = rest.find(['/', '?']).unwrap_or(rest.len());
        let (authority, tail) = rest.split_at(end);
        if authority.contains('@') {
            return Err(TrackerError::InvalidUrl(
                "user information is not supported",
            ));
        }
        let (host, port) = split_host_port(authority)?;
        let port = match (port, scheme) {
            (Some(port), _) => port,
            (None, Scheme::Http) => 80,
            (None, Scheme::Https) => 443,
            (None, Scheme::Udp) => {
                return Err(TrackerError::InvalidUrl("UDP trackers need a port"));
            }
        };
        let path_and_query = match tail {
            "" => "/".to_owned(),
            t if t.starts_with('?') => format!("/{t}"),
            t => t.to_owned(),
        };
        Ok(Self {
            scheme,
            host,
            port,
            path_and_query,
            text: text.to_owned(),
        })
    }

    /// The scheme.
    pub fn scheme(&self) -> Scheme {
        self.scheme
    }

    /// The host name or address, without brackets.
    pub fn host(&self) -> &str {
        &self.host
    }

    /// The port, explicit or the scheme's default.
    pub fn port(&self) -> u16 {
        self.port
    }

    /// Path and query, always starting with `/`.
    pub fn path_and_query(&self) -> &str {
        &self.path_and_query
    }

    /// The URL as given (trimmed).
    pub fn as_str(&self) -> &str {
        &self.text
    }

    /// Whether the host is an IP address written out, rather than a name.
    pub fn host_is_ip_literal(&self) -> bool {
        self.host.parse::<std::net::IpAddr>().is_ok()
    }

    /// The `Host` header value.
    pub fn host_header(&self) -> String {
        let host = if self.host.contains(':') {
            format!("[{}]", self.host)
        } else {
            self.host.clone()
        };
        let default = match self.scheme {
            Scheme::Http => 80,
            Scheme::Https => 443,
            Scheme::Udp => 0,
        };
        if self.port == default {
            host
        } else {
            format!("{host}:{}", self.port)
        }
    }

    /// Whether the URL's own query contains parameters that announces set themselves.
    /// Accepting them would let a tracker URL smuggle values into the request.
    pub fn has_reserved_query(&self) -> bool {
        const RESERVED: [&str; 10] = [
            "info_hash",
            "peer_id",
            "port",
            "uploaded",
            "downloaded",
            "left",
            "event",
            "numwant",
            "key",
            "compact",
        ];
        let Some((_, query)) = self.path_and_query.split_once('?') else {
            return false;
        };
        query.split('&').any(|pair| {
            let name = pair.split('=').next().unwrap_or("");
            RESERVED.iter().any(|r| name.eq_ignore_ascii_case(r))
        })
    }

    /// The scrape URL (BEP 48): the last path segment must start with `announce`, and that
    /// part becomes `scrape`. `None` if the tracker does not follow the convention.
    pub fn scrape_url(&self) -> Option<Self> {
        if self.scheme == Scheme::Udp {
            return Some(self.clone());
        }
        let (path, query) = match self.path_and_query.split_once('?') {
            Some((p, q)) => (p, Some(q)),
            None => (self.path_and_query.as_str(), None),
        };
        let slash = path.rfind('/')?;
        let name = path[slash + 1..].strip_prefix("announce")?;
        let mut scrape_path = format!("{}scrape{name}", &path[..=slash]);
        if let Some(q) = query {
            scrape_path.push('?');
            scrape_path.push_str(q);
        }
        let scheme = if self.scheme == Scheme::Https {
            "https"
        } else {
            "http"
        };
        Self::parse(&format!("{scheme}://{}{scrape_path}", self.host_header())).ok()
    }
}

impl fmt::Display for TrackerUrl {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.text)
    }
}

fn split_scheme(text: &str) -> Option<(Scheme, &str)> {
    for (prefix, scheme) in [
        ("http://", Scheme::Http),
        ("https://", Scheme::Https),
        ("udp://", Scheme::Udp),
    ] {
        if let Some(head) = text.get(..prefix.len())
            && head.eq_ignore_ascii_case(prefix)
        {
            return Some((scheme, &text[prefix.len()..]));
        }
    }
    None
}

fn split_host_port(authority: &str) -> Result<(String, Option<u16>), TrackerError> {
    let bad = TrackerError::InvalidUrl("bad host or port");
    let (host, port_text) = if let Some(stripped) = authority.strip_prefix('[') {
        let (inside, after) = stripped.split_once(']').ok_or(bad)?;
        let port = match after {
            "" => None,
            a => Some(
                a.strip_prefix(':')
                    .ok_or(TrackerError::InvalidUrl("bad host or port"))?,
            ),
        };
        if inside.parse::<std::net::Ipv6Addr>().is_err() {
            return Err(TrackerError::InvalidUrl("bad IPv6 address"));
        }
        (inside, port)
    } else {
        match authority.split_once(':') {
            Some((h, p)) if !p.contains(':') => (h, Some(p)),
            Some(_) => return Err(bad),
            None => (authority, None),
        }
    };
    let host_ok = !host.is_empty()
        && host
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'-' | b'.' | b':'));
    if !host_ok {
        return Err(TrackerError::InvalidUrl("bad host or port"));
    }
    let port = match port_text {
        None => None,
        Some(p) => Some(
            p.parse::<u16>()
                .ok()
                .filter(|&p| p != 0)
                .ok_or(TrackerError::InvalidUrl("bad port"))?,
        ),
    };
    Ok((host.to_ascii_lowercase(), port))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn parse(text: &str) -> TrackerUrl {
        TrackerUrl::parse(text).unwrap_or_else(|e| panic!("{text}: {e}"))
    }

    #[test]
    fn typical_urls() {
        let u = parse("http://tracker.example.org:6969/announce");
        assert_eq!(
            (u.scheme(), u.host(), u.port(), u.path_and_query()),
            (Scheme::Http, "tracker.example.org", 6969, "/announce")
        );
        let u = parse("  HTTPS://Example.COM/announce?passkey=abc#frag  ");
        assert_eq!(
            (u.scheme(), u.host(), u.port(), u.path_and_query()),
            (Scheme::Https, "example.com", 443, "/announce?passkey=abc")
        );
        assert_eq!(parse("http://h").path_and_query(), "/");
        assert_eq!(parse("http://h?x=1").path_and_query(), "/?x=1");
        let u = parse("udp://tracker.opentrackr.org:1337/announce");
        assert_eq!((u.scheme(), u.port()), (Scheme::Udp, 1337));
    }

    #[test]
    fn ipv6_literals() {
        let u = parse("http://[2001:db8::1]:8080/announce");
        assert_eq!((u.host(), u.port()), ("2001:db8::1", 8080));
        assert_eq!(u.host_header(), "[2001:db8::1]:8080");
        assert!(u.host_is_ip_literal());
        assert_eq!(parse("udp://[::1]:80").host(), "::1");
        assert!(!parse("http://example.com/a").host_is_ip_literal());
        assert_eq!(
            parse("http://example.com:80/a").host_header(),
            "example.com"
        );
    }

    #[test]
    fn refuses_unsafe_or_unsupported_urls() {
        for bad in [
            "ftp://h/announce",
            "h/announce",
            "",
            "http://",
            "http:///announce",
            "udp://host/announce",
            "http://h:0/a",
            "http://h:99999/a",
            "http://h:x/a",
            "http://u:p@h/a",
            "http://[::1/a",
            "http://[nope]/a",
            "http://a:b:c/a",
            "http://h/a b",
            "http://h/a\r\nHost: evil",
            "http://h/\u{e9}",
            "http://h/a\0",
            "http://exa mple.com/a",
            "http://h_x/a",
        ] {
            assert!(TrackerUrl::parse(bad).is_err(), "{bad:?} should be refused");
        }
    }

    #[test]
    fn reserved_query_parameters_are_detected() {
        assert!(parse("http://h/announce?info_hash=x").has_reserved_query());
        assert!(parse("http://h/announce?a=1&PEER_ID=x").has_reserved_query());
        assert!(!parse("http://h/announce?passkey=abc&uid=1").has_reserved_query());
        assert!(!parse("http://h/announce").has_reserved_query());
    }

    #[test]
    fn scrape_urls_follow_bep48() {
        let scrape = |u: &str| parse(u).scrape_url().map(|s| s.to_string());
        assert_eq!(
            scrape("http://h/announce").as_deref(),
            Some("http://h/scrape")
        );
        assert_eq!(
            scrape("http://h:8080/x/announce.php?k=v").as_deref(),
            Some("http://h:8080/x/scrape.php?k=v")
        );
        assert_eq!(
            scrape("https://h/announce").as_deref(),
            Some("https://h/scrape")
        );
        assert_eq!(scrape("http://h/tracker").as_deref(), None);
        assert_eq!(scrape("http://h/").as_deref(), None);
        assert_eq!(
            scrape("udp://h:1/announce").as_deref(),
            Some("udp://h:1/announce")
        );
    }
}
