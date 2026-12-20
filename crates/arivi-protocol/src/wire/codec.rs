//! Turns bytes into messages and back.

use arivi_core::{BlockRequest, PieceIndex};
use bytes::{Buf, BufMut, Bytes, BytesMut};

use super::error::WireError;
use super::message::{Message, id};

/// libtorrent's limit on one message: large enough for a bitfield of millions of
/// pieces and for extension messages, small enough to bound memory per peer.
pub const DEFAULT_MAX_MESSAGE_LEN: u32 = 1024 * 1024;

/// Splits a byte stream into messages. Holds only the size limit, so it is `Copy`
/// and one value can serve every connection.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Codec {
    max_message_len: u32,
}

impl Default for Codec {
    fn default() -> Self {
        Self {
            max_message_len: DEFAULT_MAX_MESSAGE_LEN,
        }
    }
}

impl Codec {
    /// A codec refusing messages longer than `max_message_len` bytes (id and payload).
    pub fn with_max_message_len(max_message_len: u32) -> Self {
        Self { max_message_len }
    }

    /// Removes one message from the front of `buf`.
    ///
    /// `Ok(None)` means the message is not complete yet; call again after reading more.
    /// On `Err` the stream is broken and the connection should be closed.
    /// Payloads are slices of the buffer's memory, not copies.
    pub fn decode(&self, buf: &mut BytesMut) -> Result<Option<Message>, WireError> {
        let Some(prefix) = buf.first_chunk::<4>() else {
            return Ok(None);
        };
        let len = u32::from_be_bytes(*prefix);
        if len > self.max_message_len {
            return Err(WireError::TooLarge {
                len,
                max: self.max_message_len,
            });
        }
        let total = 4 + len as usize;
        if buf.len() < total {
            // Ask for the rest in one go, so a 16 KiB block is not read in small pieces.
            buf.reserve(total - buf.len());
            return Ok(None);
        }
        buf.advance(4);
        if len == 0 {
            return Ok(Some(Message::KeepAlive));
        }
        let mut body = buf.split_to(len as usize);
        let message_id = body.get_u8();
        parse(message_id, len, body).map(Some)
    }
}

/// `body` is everything after the id byte; `len` counts the id.
fn parse(message_id: u8, len: u32, mut body: BytesMut) -> Result<Message, WireError> {
    let bad = || WireError::BadLength {
        id: message_id,
        len,
    };
    let exactly = |n: usize, body: &BytesMut| if body.len() == n { Ok(()) } else { Err(bad()) };
    let request = |body: &mut BytesMut| BlockRequest {
        piece: PieceIndex::new(body.get_u32()),
        begin: body.get_u32(),
        length: body.get_u32(),
    };
    Ok(match message_id {
        id::CHOKE => exactly(0, &body).map(|()| Message::Choke)?,
        id::UNCHOKE => exactly(0, &body).map(|()| Message::Unchoke)?,
        id::INTERESTED => exactly(0, &body).map(|()| Message::Interested)?,
        id::NOT_INTERESTED => exactly(0, &body).map(|()| Message::NotInterested)?,
        id::HAVE_ALL => exactly(0, &body).map(|()| Message::HaveAll)?,
        id::HAVE_NONE => exactly(0, &body).map(|()| Message::HaveNone)?,
        id::HAVE => exactly(4, &body).map(|()| Message::Have(PieceIndex::new(body.get_u32())))?,
        id::SUGGEST => {
            exactly(4, &body).map(|()| Message::Suggest(PieceIndex::new(body.get_u32())))?
        }
        id::ALLOWED_FAST => {
            exactly(4, &body).map(|()| Message::AllowedFast(PieceIndex::new(body.get_u32())))?
        }
        id::PORT => exactly(2, &body).map(|()| Message::Port(body.get_u16()))?,
        id::REQUEST => exactly(12, &body).map(|()| Message::Request(request(&mut body)))?,
        id::CANCEL => exactly(12, &body).map(|()| Message::Cancel(request(&mut body)))?,
        id::REJECT_REQUEST => {
            exactly(12, &body).map(|()| Message::RejectRequest(request(&mut body)))?
        }
        id::BITFIELD => Message::Bitfield(body.freeze()),
        id::PIECE => {
            if body.len() < 8 {
                return Err(bad());
            }
            let piece = PieceIndex::new(body.get_u32());
            let begin = body.get_u32();
            Message::Piece {
                piece,
                begin,
                data: body.freeze(),
            }
        }
        id::EXTENDED => {
            if body.is_empty() {
                return Err(bad());
            }
            let ext_id = body.get_u8();
            Message::Extended {
                id: ext_id,
                payload: body.freeze(),
            }
        }
        other => Message::Unknown {
            id: other,
            payload: body.freeze(),
        },
    })
}

impl Message {
    /// Appends the encoded message to `out`. Reuse one buffer to avoid allocating.
    pub fn encode_into(&self, out: &mut BytesMut) {
        out.reserve(self.encoded_len());
        // Message bodies are limited to u32 by the wire format; callers never build larger ones.
        out.put_u32(self.body_len() as u32);
        let Some(message_id) = self.id() else { return };
        out.put_u8(message_id);
        let put_request = |out: &mut BytesMut, r: &BlockRequest| {
            out.put_u32(r.piece.get());
            out.put_u32(r.begin);
            out.put_u32(r.length);
        };
        match self {
            Self::Have(p) | Self::Suggest(p) | Self::AllowedFast(p) => out.put_u32(p.get()),
            Self::Bitfield(bits) => out.put_slice(bits),
            Self::Request(r) | Self::Cancel(r) | Self::RejectRequest(r) => put_request(out, r),
            Self::Piece { piece, begin, data } => {
                out.put_u32(piece.get());
                out.put_u32(*begin);
                out.put_slice(data);
            }
            Self::Port(port) => out.put_u16(*port),
            Self::Extended {
                id: ext_id,
                payload,
            } => {
                out.put_u8(*ext_id);
                out.put_slice(payload);
            }
            Self::Unknown { payload, .. } => out.put_slice(payload),
            Self::KeepAlive
            | Self::Choke
            | Self::Unchoke
            | Self::Interested
            | Self::NotInterested
            | Self::HaveAll
            | Self::HaveNone => {}
        }
    }

    /// The encoded message as one buffer.
    pub fn to_bytes(&self) -> Bytes {
        let mut out = BytesMut::with_capacity(self.encoded_len());
        self.encode_into(&mut out);
        out.freeze()
    }
}

/// The first 13 bytes of a `piece` message carrying `data_len` bytes. A sender can write this
/// header followed by the block it read from disk, without copying the block into a message buffer.
pub fn piece_header(piece: PieceIndex, begin: u32, data_len: usize) -> [u8; 13] {
    let mut header = [0u8; 13];
    header[..4].copy_from_slice(&(9 + data_len as u32).to_be_bytes());
    header[4] = id::PIECE;
    header[5..9].copy_from_slice(&piece.get().to_be_bytes());
    header[9..].copy_from_slice(&begin.to_be_bytes());
    header
}

#[cfg(test)]
mod tests {
    use super::*;

    fn decode_all(codec: Codec, bytes: &[u8]) -> Result<Vec<Message>, WireError> {
        let mut buf = BytesMut::from(bytes);
        let mut out = Vec::new();
        while let Some(m) = codec.decode(&mut buf)? {
            out.push(m);
        }
        assert!(buf.is_empty() || out.is_empty() || buf.len() < 4 + 100_000);
        Ok(out)
    }

    #[test]
    fn every_message_round_trips() {
        let req = BlockRequest {
            piece: PieceIndex::new(3),
            begin: 16384,
            length: 16384,
        };
        let all = [
            Message::KeepAlive,
            Message::Choke,
            Message::Unchoke,
            Message::Interested,
            Message::NotInterested,
            Message::Have(PieceIndex::new(9)),
            Message::Bitfield(Bytes::from_static(&[0xa0, 0x01])),
            Message::Request(req),
            Message::Piece {
                piece: PieceIndex::new(1),
                begin: 2,
                data: Bytes::from_static(b"hello"),
            },
            Message::Cancel(req),
            Message::Port(6881),
            Message::Suggest(PieceIndex::new(4)),
            Message::HaveAll,
            Message::HaveNone,
            Message::RejectRequest(req),
            Message::AllowedFast(PieceIndex::new(5)),
            Message::Extended {
                id: 0,
                payload: Bytes::from_static(b"d1:md6:ut_pexi1eee"),
            },
            Message::Unknown {
                id: 99,
                payload: Bytes::from_static(b"??"),
            },
        ];
        for message in &all {
            let bytes = message.to_bytes();
            assert_eq!(bytes.len(), message.encoded_len(), "{}", message.name());
            assert_eq!(
                decode_all(Codec::default(), &bytes),
                Ok(vec![message.clone()]),
                "{}",
                message.name()
            );
        }
        let stream: Vec<u8> = all.iter().flat_map(|m| m.to_bytes()).collect();
        assert_eq!(decode_all(Codec::default(), &stream), Ok(all.to_vec()));
    }

    #[test]
    fn incomplete_messages_wait() {
        let bytes = Message::Piece {
            piece: PieceIndex::new(1),
            begin: 0,
            data: Bytes::from_static(&[9; 100]),
        }
        .to_bytes();
        for cut in 0..bytes.len() {
            let mut buf = BytesMut::from(&bytes[..cut]);
            assert_eq!(Codec::default().decode(&mut buf), Ok(None), "cut at {cut}");
            assert!(buf.len() >= cut.min(4).min(buf.len()));
        }
    }

    #[test]
    fn wrong_lengths_are_errors() {
        let cases: &[(&[u8], u8)] = &[
            (&[0, 0, 0, 2, 0, 9], 0),             // choke with a payload
            (&[0, 0, 0, 4, 4, 0, 0, 0], 4),       // have too short
            (&[0, 0, 0, 6, 4, 0, 0, 0, 0, 0], 4), // have too long
            (&[0, 0, 0, 5, 6, 0, 0, 0, 0], 6),    // request too short
            (&[0, 0, 0, 5, 7, 0, 0, 0, 0], 7),    // piece without begin
            (&[0, 0, 0, 2, 9, 1], 9),             // port too short
            (&[0, 0, 0, 1, 20], 20),              // extended without a sub-id
            (&[0, 0, 0, 2, 14, 0], 14),           // have-all with a payload
        ];
        for (bytes, expected_id) in cases {
            let error = decode_all(Codec::default(), bytes).expect_err("must be rejected");
            assert!(
                matches!(error, WireError::BadLength { id, .. } if id == *expected_id),
                "{bytes:?}: {error}"
            );
        }
    }

    #[test]
    fn oversized_messages_are_refused_before_buffering() {
        let mut buf = BytesMut::from(&[0xff, 0xff, 0xff, 0xff][..]);
        assert!(matches!(
            Codec::default().decode(&mut buf),
            Err(WireError::TooLarge { .. })
        ));
        let small = Codec::with_max_message_len(10);
        let mut buf = BytesMut::from(&[0, 0, 0, 11, 5][..]);
        assert_eq!(
            small.decode(&mut buf),
            Err(WireError::TooLarge { len: 11, max: 10 })
        );
        let mut buf = BytesMut::from(&[0, 0, 0, 10, 99, 0, 0, 0, 0, 0, 0, 0, 0, 0][..]);
        assert!(
            small
                .decode(&mut buf)
                .expect("exactly at the limit")
                .is_some()
        );
    }

    #[test]
    fn payloads_share_the_read_buffer() {
        let message = Message::Piece {
            piece: PieceIndex::new(0),
            begin: 0,
            data: Bytes::from(vec![5u8; 16384]),
        };
        let mut buf = BytesMut::new();
        message.encode_into(&mut buf);
        let start = buf.as_ptr() as usize;
        let Some(Message::Piece { data, .. }) = Codec::default().decode(&mut buf).expect("valid")
        else {
            panic!("expected a piece");
        };
        // The block still lives where it was read; nothing was copied.
        assert_eq!(data.as_ptr() as usize, start + 13);
    }

    #[test]
    fn piece_header_matches_the_encoder() {
        let data = Bytes::from_static(&[1, 2, 3]);
        let whole = Message::Piece {
            piece: PieceIndex::new(7),
            begin: 99,
            data: data.clone(),
        }
        .to_bytes();
        assert_eq!(whole[..13], piece_header(PieceIndex::new(7), 99, 3));
        assert_eq!(whole[13..], data[..]);
    }
}
