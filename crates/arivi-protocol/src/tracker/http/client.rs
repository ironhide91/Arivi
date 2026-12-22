//! An HTTP(S) client for tracker requests.

use std::net::{IpAddr, SocketAddr};
use std::sync::Arc;
use std::time::Duration;

use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt};
use tokio::net::TcpStream;
use tokio::time::timeout;
use tokio_rustls::TlsConnector;
use tokio_rustls::rustls::pki_types::ServerName;
use tokio_rustls::rustls::{ClientConfig, RootCertStore};

use super::super::error::TrackerError;
use super::super::url::{Scheme, TrackerUrl};
use super::wire::{self, Framing};

/// Limits and identity of the HTTP client.
#[derive(Debug, Clone)]
pub struct HttpConfig {
    /// Time for the whole request, redirects included. libtorrent: 10 s.
    pub timeout: Duration,
    /// Largest response body accepted. libtorrent: 1 MiB.
    pub max_body: usize,
    /// Redirects followed.
    pub max_redirects: u32,
    /// Sent as `User-Agent`.
    pub user_agent: String,
    /// Allow a tracker whose *name* resolves to a private address. Off by default; see
    /// [`TrackerError::PrivateAddress`]. Trackers given as IP addresses are always allowed.
    pub allow_private_resolution: bool,
}

impl Default for HttpConfig {
    fn default() -> Self {
        Self {
            timeout: Duration::from_secs(10),
            max_body: 1024 * 1024,
            max_redirects: 5,
            user_agent: concat!("Arivi/", env!("CARGO_PKG_VERSION")).to_owned(),
            allow_private_resolution: false,
        }
    }
}

/// Makes GET requests to trackers over HTTP and HTTPS.
#[derive(Clone)]
pub struct HttpClient {
    config: HttpConfig,
    tls: TlsConnector,
}

impl std::fmt::Debug for HttpClient {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("HttpClient")
            .field("config", &self.config)
            .finish_non_exhaustive()
    }
}

impl HttpClient {
    /// Creates a client that trusts the certificate authorities bundled with `webpki-roots`.
    pub fn new(config: HttpConfig) -> Result<Self, TrackerError> {
        let mut roots = RootCertStore::empty();
        roots.extend(webpki_roots::TLS_SERVER_ROOTS.iter().cloned());
        // The `ring` backend has no post-quantum key exchange, which is why rustls deprecates it.
        // We use it because the alternative (`aws-lc-rs`) is hard to build on Windows, and
        // tracker announces carry nothing that needs long-term secrecy. See ADR 0006.
        #[allow(deprecated)]
        let provider = Arc::new(tokio_rustls::rustls::crypto::ring::default_provider());
        let tls = ClientConfig::builder_with_provider(provider)
            .with_safe_default_protocol_versions()
            .map_err(|e| TrackerError::Tls(e.to_string()))?
            .with_root_certificates(roots)
            .with_no_client_auth();
        Ok(Self {
            config,
            tls: TlsConnector::from(Arc::new(tls)),
        })
    }

    /// Like [`HttpClient::new`] but trusting exactly the given configuration, for tests with private certificate authorities.
    pub fn with_tls_config(config: HttpConfig, tls: Arc<ClientConfig>) -> Self {
        Self {
            config,
            tls: TlsConnector::from(tls),
        }
    }

    /// Fetches `target` (path and query) from the tracker and returns the body of a 200 response.
    pub async fn get(&self, url: &TrackerUrl, target: &str) -> Result<Vec<u8>, TrackerError> {
        timeout(
            self.config.timeout,
            self.get_following_redirects(url, target),
        )
        .await
        .map_err(|_| TrackerError::Timeout)?
    }

    async fn get_following_redirects(
        &self,
        url: &TrackerUrl,
        target: &str,
    ) -> Result<Vec<u8>, TrackerError> {
        let mut url = url.clone();
        let mut target = target.to_owned();
        // Redirects only ever change the destination, so the name-versus-address rule is judged on the original host.
        let original_is_name = !url.host_is_ip_literal();
        for _ in 0..=self.config.max_redirects {
            let (head, body) = self.exchange(&url, &target, original_is_name).await?;
            match head.status {
                200 => return Ok(body),
                301 | 302 | 303 | 307 | 308 => {
                    let location = head
                        .location
                        .ok_or(TrackerError::InvalidResponse("redirect without Location"))?;
                    (url, target) = resolve_redirect(&url, &location)?;
                }
                other => return Err(TrackerError::HttpStatus(other)),
            }
        }
        Err(TrackerError::TooManyRedirects)
    }

    async fn exchange(
        &self,
        url: &TrackerUrl,
        target: &str,
        original_is_name: bool,
    ) -> Result<(wire::Head, Vec<u8>), TrackerError> {
        let tcp = self.connect(url, original_is_name).await?;
        let request = format!(
            "GET {target} HTTP/1.1\r\nHost: {}\r\nUser-Agent: {}\r\nAccept-Encoding: identity\r\nConnection: close\r\n\r\n",
            url.host_header(),
            self.config.user_agent,
        );
        match url.scheme() {
            Scheme::Http => read_response(tcp, request.as_bytes(), self.config.max_body).await,
            Scheme::Https => {
                let name = ServerName::try_from(url.host().to_owned())
                    .map_err(|_| TrackerError::Tls("invalid server name".into()))?;
                let stream = self
                    .tls
                    .connect(name, tcp)
                    .await
                    .map_err(|e| TrackerError::Tls(e.to_string()))?;
                read_response(stream, request.as_bytes(), self.config.max_body).await
            }
            Scheme::Udp => Err(TrackerError::Unsupported("udp URL in the HTTP client")),
        }
    }

    async fn connect(
        &self,
        url: &TrackerUrl,
        original_is_name: bool,
    ) -> Result<TcpStream, TrackerError> {
        let addresses: Vec<SocketAddr> = tokio::net::lookup_host((url.host(), url.port()))
            .await
            .map_err(|_| TrackerError::Resolve(url.host().to_owned()))?
            .collect();
        if addresses.is_empty() {
            return Err(TrackerError::Resolve(url.host().to_owned()));
        }
        let mut last_error = None;
        for address in addresses {
            if original_is_name && !self.config.allow_private_resolution && is_local(address.ip()) {
                last_error = Some(TrackerError::PrivateAddress(address.ip()));
                continue;
            }
            match TcpStream::connect(address).await {
                Ok(stream) => return Ok(stream),
                Err(e) => last_error = Some(e.into()),
            }
        }
        Err(last_error.unwrap_or(TrackerError::Resolve(url.host().to_owned())))
    }
}

/// Loopback, private, link-local and unspecified addresses.
pub(crate) fn is_local(ip: IpAddr) -> bool {
    match ip {
        IpAddr::V4(v4) => {
            v4.is_loopback() || v4.is_private() || v4.is_link_local() || v4.is_unspecified()
        }
        IpAddr::V6(v6) => {
            let first = v6.segments()[0];
            v6.is_loopback()
                || v6.is_unspecified()
                || (first & 0xfe00) == 0xfc00
                || (first & 0xffc0) == 0xfe80
                || v6.to_ipv4_mapped().is_some_and(|v4| is_local(v4.into()))
        }
    }
}

/// Turns a `Location` header into the next URL and request target.
fn resolve_redirect(
    current: &TrackerUrl,
    location: &str,
) -> Result<(TrackerUrl, String), TrackerError> {
    let next = if location.starts_with('/') {
        let scheme = if current.scheme() == Scheme::Https {
            "https"
        } else {
            "http"
        };
        TrackerUrl::parse(&format!("{scheme}://{}{location}", current.host_header()))?
    } else {
        TrackerUrl::parse(location)?
    };
    if next.scheme() == Scheme::Udp {
        return Err(TrackerError::Unsupported("redirect to a UDP tracker"));
    }
    let target = next.path_and_query().to_owned();
    Ok((next, target))
}

async fn read_response<S: AsyncRead + AsyncWrite + Unpin>(
    mut stream: S,
    request: &[u8],
    max_body: usize,
) -> Result<(wire::Head, Vec<u8>), TrackerError> {
    stream.write_all(request).await?;
    let mut buf: Vec<u8> = Vec::with_capacity(4096);
    let mut chunk = [0u8; 8192];
    let (head, used) = loop {
        if let Some(parsed) = wire::parse_head(&buf)? {
            break parsed;
        }
        let n = stream.read(&mut chunk).await?;
        if n == 0 {
            return Err(TrackerError::InvalidResponse(
                "connection closed before the response head",
            ));
        }
        buf.extend_from_slice(&chunk[..n]);
    };
    let mut body = buf.split_off(used);
    loop {
        match head.framing {
            Framing::Length(len) => {
                if len > max_body as u64 {
                    return Err(TrackerError::TooLarge);
                }
                if body.len() as u64 >= len {
                    body.truncate(len as usize);
                    return Ok((head, body));
                }
            }
            Framing::Chunked => {
                if let Some(decoded) = wire::decode_chunked(&body, max_body)? {
                    return Ok((head, decoded));
                }
                if body.len() > max_body + max_body / 2 + 1024 {
                    return Err(TrackerError::TooLarge);
                }
            }
            Framing::UntilClose => {
                if body.len() > max_body {
                    return Err(TrackerError::TooLarge);
                }
            }
        }
        let n = stream.read(&mut chunk).await?;
        if n == 0 {
            return match head.framing {
                Framing::UntilClose => Ok((head, body)),
                _ => Err(TrackerError::InvalidResponse("connection closed mid-body")),
            };
        }
        body.extend_from_slice(&chunk[..n]);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn local_addresses() {
        for local in [
            "127.0.0.1",
            "10.1.2.3",
            "172.16.0.1",
            "192.168.1.1",
            "169.254.0.1",
            "0.0.0.0",
            "::1",
            "::",
            "fc00::1",
            "fd12::1",
            "fe80::1",
            "::ffff:127.0.0.1",
        ] {
            assert!(is_local(local.parse().expect("ip")), "{local}");
        }
        for public in [
            "8.8.8.8",
            "1.1.1.1",
            "172.32.0.1",
            "2001:db8::1",
            "2606:4700::1111",
        ] {
            assert!(!is_local(public.parse().expect("ip")), "{public}");
        }
    }

    #[test]
    fn redirect_targets() {
        let base = TrackerUrl::parse("https://t.example:8443/announce?x=1").expect("url");
        let (url, target) = resolve_redirect(&base, "/new?y=2").expect("relative");
        assert_eq!(
            (url.to_string().as_str(), target.as_str()),
            ("https://t.example:8443/new?y=2", "/new?y=2")
        );
        let (url, _) = resolve_redirect(&base, "http://other.example/a").expect("absolute");
        assert_eq!(url.host(), "other.example");
        assert!(resolve_redirect(&base, "udp://h:1").is_err());
        assert!(resolve_redirect(&base, "ftp://h/x").is_err());
    }
}
