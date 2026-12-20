//! The state of one peer connection, independent of sockets.
//!
//! [`PeerSession`] tracks choking and interest in both directions, which pieces the
//! peer has, and the requests in flight each way. Incoming messages go through
//! [`PeerSession::receive`], which validates them and returns an [`Event`]; actions
//! we take go through methods that update the state and return the [`Message`] to send.
//! Because it does no I/O it can be tested exhaustively and fuzzed.
//!
//! Policy follows libtorrent: a request that is merely unwelcome (out of range, while
//! choked, too many) is refused and counted, and the peer is dropped only when the
//! count grows too large; a Fast Extension message without negotiation, a wrong-size
//! bitfield or a bad piece number ends the connection at once.

use std::collections::{HashSet, VecDeque};

use arivi_core::{Bitfield, BitfieldError, BlockRequest, PieceIndex};
use bytes::Bytes;

use super::handshake::ReservedBits;
use super::message::Message;

/// Limits applied to one peer.
#[derive(Debug, Clone, Copy)]
pub struct SessionConfig {
    /// Pieces in the torrent.
    pub num_pieces: u32,
    /// Requests from the peer we keep waiting.
    pub max_inbound_requests: usize,
    /// Requests of ours in flight to the peer.
    pub max_outbound_requests: usize,
    /// Longest block we will serve or ask for.
    pub max_block_length: u32,
    /// Refused requests tolerated before giving up on the peer.
    pub max_invalid_requests: u32,
    /// `allowed fast` pieces remembered from the peer.
    pub max_allowed_fast: usize,
}

impl SessionConfig {
    /// Sensible limits for a torrent of `num_pieces`.
    pub fn new(num_pieces: u32) -> Self {
        Self {
            num_pieces,
            max_inbound_requests: 500,
            max_outbound_requests: 500,
            max_block_length: 128 * 1024,
            max_invalid_requests: 50,
            max_allowed_fast: 64,
        }
    }
}

/// A fault that ends the connection.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
#[non_exhaustive]
pub enum ProtocolError {
    /// A Fast Extension message although it was not negotiated.
    #[error("{0} message without the Fast Extension")]
    FastNotNegotiated(&'static str),
    /// An extension protocol message although it was not negotiated.
    #[error("extended message without the extension protocol")]
    ExtensionsNotNegotiated,
    /// A piece number at or beyond the number of pieces.
    #[error("piece index {0} out of range")]
    PieceOutOfRange(u32),
    /// A bitfield of the wrong size.
    #[error("invalid bitfield: {0}")]
    InvalidBitfield(#[from] BitfieldError),
    /// The peer keeps sending requests we have to refuse.
    #[error("too many invalid requests")]
    TooManyInvalidRequests,
}

/// Why an incoming request was not queued.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Refusal {
    /// Piece beyond the torrent.
    OutOfRange,
    /// Zero or too long.
    BadLength,
    /// We are choking the peer and the piece is not in its allowed-fast set.
    /// Normal if the request crossed our `choke` on the wire.
    Choked,
    /// Too many requests waiting already.
    QueueFull,
    /// The same request is already waiting.
    Duplicate,
}

impl Refusal {
    /// Whether this suggests a misbehaving peer, as opposed to a race.
    pub fn is_invalid(self) -> bool {
        matches!(self, Self::OutOfRange | Self::BadLength)
    }
}

/// Why we cannot send a request.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RequestError {
    /// Piece beyond the torrent, or an unusable length.
    Invalid,
    /// The peer does not have the piece.
    PeerLacksPiece,
    /// The peer is choking us and the piece is not allowed-fast.
    Choked,
    /// Too many requests in flight.
    QueueFull,
    /// Already requested.
    Duplicate,
}

/// What a received message means for the connection.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Event {
    /// Keep-alive.
    KeepAlive,
    /// The peer choked us. Without the Fast Extension every request in flight is
    /// void and is returned in `dropped`; with it they stay until served or rejected.
    Choked {
        /// Requests that will never be answered.
        dropped: Vec<BlockRequest>,
    },
    /// The peer unchoked us.
    Unchoked,
    /// The peer wants pieces from us.
    Interested,
    /// The peer wants nothing from us.
    NotInterested,
    /// The peer has a new piece.
    PeerHas(PieceIndex),
    /// The peer announced all its pieces at once (bitfield, have-all or have-none).
    PeerPieces {
        /// How many pieces the peer has.
        count: u32,
    },
    /// A request was queued; read the block and answer with [`PeerSession::serve`].
    Request(BlockRequest),
    /// A request was not queued. If the Fast Extension is on, answer with
    /// [`PeerSession::reject`]; otherwise stay silent.
    RequestRefused {
        /// The request.
        request: BlockRequest,
        /// Why.
        reason: Refusal,
    },
    /// The peer withdrew a queued request.
    Cancelled(BlockRequest),
    /// A block we asked for.
    Block {
        /// The request it answers.
        request: BlockRequest,
        /// The data.
        data: Bytes,
    },
    /// A block we did not ask for, or no longer wait for (cancelled or choked away).
    UnrequestedBlock(BlockRequest),
    /// The peer will not serve one of our requests.
    RequestRejected(BlockRequest),
    /// A `reject request` for something we did not ask.
    UnknownReject(BlockRequest),
    /// The peer suggests a piece.
    Suggest(PieceIndex),
    /// The peer lets us request this piece even while choked.
    AllowedFast(PieceIndex),
    /// The peer's DHT port.
    Port(u16),
    /// An extension protocol message for the extension layer.
    Extended {
        /// The extension id.
        id: u8,
        /// The payload.
        payload: Bytes,
    },
    /// A message id we do not know. Ignored.
    Unknown(u8),
    /// Harmless and ignored: a repeated `have`, a cancel for nothing.
    Ignored,
}

/// One peer connection's protocol state.
#[derive(Debug)]
pub struct PeerSession {
    config: SessionConfig,
    fast: bool,
    extensions: bool,
    am_choking: bool,
    am_interested: bool,
    peer_choking: bool,
    peer_interested: bool,
    peer_pieces: Bitfield,
    allowed_fast_from_peer: Vec<PieceIndex>,
    allowed_fast_to_peer: Vec<PieceIndex>,
    inbound: VecDeque<BlockRequest>,
    outbound: HashSet<BlockRequest>,
    invalid_requests: u32,
}

impl PeerSession {
    /// Starts a session after the handshake. A feature is on only if both sides announced it.
    pub fn new(config: SessionConfig, ours: ReservedBits, theirs: ReservedBits) -> Self {
        Self {
            fast: ours.fast() && theirs.fast(),
            extensions: ours.extension_protocol() && theirs.extension_protocol(),
            am_choking: true,
            am_interested: false,
            peer_choking: true,
            peer_interested: false,
            peer_pieces: Bitfield::none(config.num_pieces),
            allowed_fast_from_peer: Vec::new(),
            allowed_fast_to_peer: Vec::new(),
            inbound: VecDeque::new(),
            outbound: HashSet::new(),
            invalid_requests: 0,
            config,
        }
    }

    /// Whether the Fast Extension is in use.
    pub fn fast_extension(&self) -> bool {
        self.fast
    }

    /// Whether the extension protocol (BEP 10) is in use.
    pub fn extension_protocol(&self) -> bool {
        self.extensions
    }

    /// Whether we are choking the peer.
    pub fn am_choking(&self) -> bool {
        self.am_choking
    }

    /// Whether we want pieces from the peer.
    pub fn am_interested(&self) -> bool {
        self.am_interested
    }

    /// Whether the peer is choking us.
    pub fn peer_choking(&self) -> bool {
        self.peer_choking
    }

    /// Whether the peer wants pieces from us.
    pub fn peer_interested(&self) -> bool {
        self.peer_interested
    }

    /// The pieces the peer has.
    pub fn peer_pieces(&self) -> &Bitfield {
        &self.peer_pieces
    }

    /// Our requests in flight.
    pub fn outbound_requests(&self) -> usize {
        self.outbound.len()
    }

    /// The peer's requests waiting for us.
    pub fn inbound_requests(&self) -> usize {
        self.inbound.len()
    }

    /// Pieces the peer lets us request while it chokes us.
    pub fn allowed_fast_from_peer(&self) -> &[PieceIndex] {
        &self.allowed_fast_from_peer
    }

    // ---- incoming ---------------------------------------------------------

    /// Applies a message from the peer.
    pub fn receive(&mut self, message: Message) -> Result<Event, ProtocolError> {
        if message.is_fast_extension() && !self.fast {
            return Err(ProtocolError::FastNotNegotiated(message.name()));
        }
        Ok(match message {
            Message::KeepAlive => Event::KeepAlive,
            Message::Choke => self.on_choke(),
            Message::Unchoke => {
                self.peer_choking = false;
                Event::Unchoked
            }
            Message::Interested => {
                self.peer_interested = true;
                Event::Interested
            }
            Message::NotInterested => {
                self.peer_interested = false;
                Event::NotInterested
            }
            Message::Have(piece) => {
                self.check_piece(piece)?;
                if self.peer_pieces.set(piece) {
                    Event::PeerHas(piece)
                } else {
                    Event::Ignored
                }
            }
            Message::Bitfield(bytes) => {
                self.peer_pieces = Bitfield::from_wire_lenient(&bytes, self.config.num_pieces)?;
                Event::PeerPieces {
                    count: self.peer_pieces.count(),
                }
            }
            Message::HaveAll => {
                self.peer_pieces = Bitfield::all(self.config.num_pieces);
                Event::PeerPieces {
                    count: self.config.num_pieces,
                }
            }
            Message::HaveNone => {
                self.peer_pieces = Bitfield::none(self.config.num_pieces);
                Event::PeerPieces { count: 0 }
            }
            Message::Request(request) => self.on_request(request)?,
            Message::Cancel(request) => match self.inbound.iter().position(|r| *r == request) {
                Some(position) => {
                    self.inbound.remove(position);
                    Event::Cancelled(request)
                }
                None => Event::Ignored,
            },
            Message::Piece { piece, begin, data } => {
                // A block longer than u32::MAX cannot exist: the codec limits messages to 1 MiB.
                let request = BlockRequest {
                    piece,
                    begin,
                    length: data.len() as u32,
                };
                if self.outbound.remove(&request) {
                    Event::Block { request, data }
                } else {
                    Event::UnrequestedBlock(request)
                }
            }
            Message::RejectRequest(request) => {
                if self.outbound.remove(&request) {
                    Event::RequestRejected(request)
                } else {
                    Event::UnknownReject(request)
                }
            }
            Message::Suggest(piece) => {
                self.check_piece(piece)?;
                Event::Suggest(piece)
            }
            Message::AllowedFast(piece) => {
                self.check_piece(piece)?;
                if !self.allowed_fast_from_peer.contains(&piece)
                    && self.allowed_fast_from_peer.len() < self.config.max_allowed_fast
                {
                    self.allowed_fast_from_peer.push(piece);
                }
                Event::AllowedFast(piece)
            }
            Message::Port(port) => Event::Port(port),
            Message::Extended { id, payload } => {
                if !self.extensions {
                    return Err(ProtocolError::ExtensionsNotNegotiated);
                }
                Event::Extended { id, payload }
            }
            Message::Unknown { id, .. } => Event::Unknown(id),
        })
    }

    fn check_piece(&self, piece: PieceIndex) -> Result<(), ProtocolError> {
        if piece.get() < self.config.num_pieces {
            Ok(())
        } else {
            Err(ProtocolError::PieceOutOfRange(piece.get()))
        }
    }

    fn on_choke(&mut self) -> Event {
        self.peer_choking = true;
        // Without the Fast Extension a choke voids every request in flight.
        let dropped = if self.fast {
            Vec::new()
        } else {
            self.outbound.drain().collect()
        };
        Event::Choked { dropped }
    }

    fn on_request(&mut self, request: BlockRequest) -> Result<Event, ProtocolError> {
        let refusal = if request.piece.get() >= self.config.num_pieces {
            Some(Refusal::OutOfRange)
        } else if request.length == 0 || request.length > self.config.max_block_length {
            Some(Refusal::BadLength)
        } else if self.am_choking && !self.allowed_fast_to_peer.contains(&request.piece) {
            Some(Refusal::Choked)
        } else if self.inbound.contains(&request) {
            Some(Refusal::Duplicate)
        } else if self.inbound.len() >= self.config.max_inbound_requests {
            Some(Refusal::QueueFull)
        } else {
            None
        };
        let Some(reason) = refusal else {
            self.inbound.push_back(request);
            return Ok(Event::Request(request));
        };
        if reason.is_invalid() {
            self.invalid_requests += 1;
            if self.invalid_requests > self.config.max_invalid_requests {
                return Err(ProtocolError::TooManyInvalidRequests);
            }
        }
        Ok(Event::RequestRefused { request, reason })
    }

    // ---- outgoing ---------------------------------------------------------

    /// The message announcing which pieces we have right after the handshake: with the
    /// Fast Extension a complete or empty set is one short message, otherwise a bitfield.
    pub fn announce_pieces(&self, ours: &Bitfield) -> Message {
        if self.fast && ours.is_complete() && !ours.is_empty() {
            Message::HaveAll
        } else if self.fast && ours.count() == 0 {
            Message::HaveNone
        } else {
            Message::Bitfield(Bytes::copy_from_slice(ours.as_bytes()))
        }
    }

    /// Chokes the peer. Returns the messages to send: `choke`, then, with the Fast Extension,
    /// a `reject request` for every waiting request that is not allowed-fast. Without it the
    /// peer discards its requests itself, so ours are dropped silently.
    pub fn choke(&mut self) -> Vec<Message> {
        if self.am_choking {
            return Vec::new();
        }
        self.am_choking = true;
        let mut messages = vec![Message::Choke];
        let allowed = &self.allowed_fast_to_peer;
        let (keep, refuse): (VecDeque<_>, VecDeque<_>) = std::mem::take(&mut self.inbound)
            .into_iter()
            .partition(|r| self.fast && allowed.contains(&r.piece));
        self.inbound = keep;
        if self.fast {
            messages.extend(refuse.into_iter().map(Message::RejectRequest));
        }
        messages
    }

    /// Unchokes the peer; `None` if already unchoked.
    pub fn unchoke(&mut self) -> Option<Message> {
        std::mem::replace(&mut self.am_choking, false).then_some(Message::Unchoke)
    }

    /// Declares interest; `None` if already interested.
    pub fn interested(&mut self) -> Option<Message> {
        (!std::mem::replace(&mut self.am_interested, true)).then_some(Message::Interested)
    }

    /// Withdraws interest; `None` if not interested.
    pub fn not_interested(&mut self) -> Option<Message> {
        std::mem::replace(&mut self.am_interested, false).then_some(Message::NotInterested)
    }

    /// Lets the peer request `piece` while choked. `None` without the Fast Extension,
    /// for a bad piece, or if already allowed.
    pub fn allow_fast(&mut self, piece: PieceIndex) -> Option<Message> {
        if !self.fast
            || self.check_piece(piece).is_err()
            || self.allowed_fast_to_peer.contains(&piece)
        {
            return None;
        }
        self.allowed_fast_to_peer.push(piece);
        Some(Message::AllowedFast(piece))
    }

    /// Whether we could ask the peer for `piece` now.
    pub fn can_request(&self, piece: PieceIndex) -> bool {
        self.peer_pieces.get(piece)
            && (!self.peer_choking || self.allowed_fast_from_peer.contains(&piece))
    }

    /// Records and builds a request. The caller makes sure the block lies inside the piece.
    pub fn request(&mut self, request: BlockRequest) -> Result<Message, RequestError> {
        if request.piece.get() >= self.config.num_pieces
            || request.length == 0
            || request.length > self.config.max_block_length
        {
            return Err(RequestError::Invalid);
        }
        if !self.peer_pieces.get(request.piece) {
            return Err(RequestError::PeerLacksPiece);
        }
        if self.peer_choking && !self.allowed_fast_from_peer.contains(&request.piece) {
            return Err(RequestError::Choked);
        }
        if self.outbound.len() >= self.config.max_outbound_requests {
            return Err(RequestError::QueueFull);
        }
        if !self.outbound.insert(request) {
            return Err(RequestError::Duplicate);
        }
        Ok(Message::Request(request))
    }

    /// Withdraws a request in flight; `None` if it was not.
    pub fn cancel(&mut self, request: BlockRequest) -> Option<Message> {
        self.outbound
            .remove(&request)
            .then_some(Message::Cancel(request))
    }

    /// Marks a queued request as being answered. `false` means it was cancelled or
    /// refused in the meantime, and the block must not be sent.
    pub fn serve(&mut self, request: BlockRequest) -> bool {
        match self.inbound.iter().position(|r| *r == request) {
            Some(position) => {
                self.inbound.remove(position);
                true
            }
            None => false,
        }
    }

    /// Declines a queued or just-refused request: a `reject request` with the Fast Extension, otherwise nothing.
    pub fn reject(&mut self, request: BlockRequest) -> Option<Message> {
        if let Some(position) = self.inbound.iter().position(|r| *r == request) {
            self.inbound.remove(position);
        }
        self.fast.then_some(Message::RejectRequest(request))
    }
}

#[cfg(test)]
mod tests;
