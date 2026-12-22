use std::io;
use std::net::IpAddr;

/// Why talking to a tracker failed.
#[derive(Debug, thiserror::Error)]
#[non_exhaustive]
pub enum TrackerError {
    /// The tracker URL cannot be used.
    #[error("invalid tracker URL: {0}")]
    InvalidUrl(&'static str),
    /// The tracker answered with `failure reason`.
    #[error("tracker refused: {0}")]
    Failure(String),
    /// The answer is not a valid tracker response.
    #[error("invalid tracker response: {0}")]
    InvalidResponse(&'static str),
    /// An HTTP status other than 200 (after redirects).
    #[error("HTTP status {0}")]
    HttpStatus(u16),
    /// More redirects than allowed.
    #[error("too many redirects")]
    TooManyRedirects,
    /// The response is larger than the limit.
    #[error("response too large")]
    TooLarge,
    /// No answer in time.
    #[error("timed out")]
    Timeout,
    /// The host name did not resolve.
    #[error("could not resolve {0}")]
    Resolve(String),
    /// A public tracker name resolved to a private address, which is how a
    /// malicious tracker URL can be used to probe the local network.
    #[error("refusing to contact private address {0}")]
    PrivateAddress(IpAddr),
    /// A socket error.
    #[error("connection error: {0}")]
    Io(#[from] io::Error),
    /// A TLS error.
    #[error("TLS error: {0}")]
    Tls(String),
    /// A feature this tracker or client does not support.
    #[error("unsupported: {0}")]
    Unsupported(&'static str),
}

/// Errors hold `io::Error`, which cannot be compared; tests compare messages instead.
#[cfg(test)]
impl PartialEq for TrackerError {
    fn eq(&self, other: &Self) -> bool {
        self.to_string() == other.to_string()
    }
}
