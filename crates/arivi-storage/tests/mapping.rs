//! The piece to file mapping, checked against a byte-by-byte model.

mod common;

use arivi_core::{FileIndex, FilePriorities, FilePriority, PieceIndex};
use arivi_storage::{FileMap, FileSlice};
use common::{FileSpec, build_without_content, file, pad};
use proptest::prelude::*;

fn specs(lengths: &[(usize, bool)]) -> Vec<FileSpec> {
    lengths
        .iter()
        .enumerate()
        .map(|(i, (len, is_pad))| {
            if *is_pad {
                FileSpec {
                    path: vec![".pad".to_owned(), i.to_string()],
                    len: *len,
                    pad: true,
                }
            } else {
                file(&[&format!("f{i}")], *len)
            }
        })
        .collect()
}

/// The slow, obviously correct version: ask for every byte which file it belongs to.
fn model(lengths: &[(usize, bool)], absolute: usize) -> (usize, usize, bool) {
    let mut start = 0;
    for (index, (len, is_pad)) in lengths.iter().enumerate() {
        if absolute < start + len {
            return (index, absolute - start, *is_pad);
        }
        start += len;
    }
    unreachable!("byte outside the torrent")
}

proptest! {
    #[test]
    fn slices_cover_the_request_exactly(
        lengths in prop::collection::vec((0usize..60, any::<bool>()), 1..14),
        piece_length in 1u32..48,
        piece_pick in any::<prop::sample::Index>(),
        start_pick in any::<prop::sample::Index>(),
        len_pick in any::<prop::sample::Index>(),
    ) {
        let total: usize = lengths.iter().map(|l| l.0).sum();
        prop_assume!(total > 0);
        let info = build_without_content(&specs(&lengths), piece_length);
        let map = FileMap::new(&info);
        let layout = *map.layout();
        let piece = PieceIndex::new(piece_pick.index(layout.num_pieces() as usize) as u32);
        let size = layout.piece_size(piece).expect("piece");
        let offset = start_pick.index(size as usize + 1) as u32;
        let len = len_pick.index((size - offset) as usize + 1) as u32;

        let slices: Vec<FileSlice> = map.slices(piece, offset, len).expect("in range").collect();
        // contiguous in the caller's buffer, no empty slices, total length right
        let mut expected_buffer = 0;
        for slice in &slices {
            prop_assert!(slice.len > 0);
            prop_assert_eq!(slice.buffer_offset, expected_buffer);
            expected_buffer += slice.len;
        }
        prop_assert_eq!(expected_buffer, len);
        // every byte lands in the file the model says, at the offset the model says
        let base = layout.piece_offset(piece).expect("piece") as usize + offset as usize;
        for slice in &slices {
            for k in 0..slice.len as usize {
                let (file, within, is_pad) = model(&lengths, base + slice.buffer_offset as usize + k);
                prop_assert_eq!(slice.file, FileIndex::new(file as u32));
                prop_assert_eq!(slice.file_offset as usize + k, within);
                prop_assert_eq!(slice.pad, is_pad);
            }
        }
    }

    #[test]
    fn piece_priority_is_the_highest_overlapping_non_pad_file(
        lengths in prop::collection::vec((0usize..60, any::<bool>()), 1..10),
        levels in prop::collection::vec(0u8..8, 10),
        piece_length in 1u32..48,
    ) {
        let total: usize = lengths.iter().map(|l| l.0).sum();
        prop_assume!(total > 0);
        let info = build_without_content(&specs(&lengths), piece_length);
        let map = FileMap::new(&info);
        let mut priorities = FilePriorities::new(lengths.len());
        for (i, level) in levels.iter().take(lengths.len()).enumerate() {
            priorities.set(FileIndex::new(i as u32), FilePriority::new(*level).expect("0..8"));
        }
        let result = map.piece_priorities(&priorities);
        prop_assert_eq!(result.len(), map.layout().num_pieces() as usize);
        for (piece, got) in result.iter().enumerate() {
            let (from, to) = (piece * piece_length as usize, ((piece + 1) * piece_length as usize).min(total));
            let wanted = (from..to)
                .map(|byte| model(&lengths, byte))
                .filter(|(_, _, is_pad)| !is_pad)
                .map(|(index, _, _)| levels[index])
                .max()
                .unwrap_or(0);
            prop_assert_eq!(got.get(), wanted, "piece {}", piece);
        }
    }
}

#[test]
fn piece_ranges_of_files() {
    let info = build_without_content(
        &[file(&["a"], 10), file(&["e"], 0), pad(6), file(&["b"], 20)],
        16,
    );
    let map = FileMap::new(&info);
    let range = |i| {
        map.piece_range(FileIndex::new(i))
            .map(|r| (r.start().get(), r.end().get()))
    };
    assert_eq!(range(0), Some((0, 0)));
    assert_eq!(range(1), None, "an empty file has no pieces");
    assert_eq!(range(2), Some((0, 0)));
    assert_eq!(range(3), Some((1, 2)));
    assert_eq!(range(9), None);
}

#[test]
fn lookups_stay_fast_with_many_files() {
    let many: Vec<_> = (0..20_000)
        .map(|i| file(&[&format!("f{i}")], 100))
        .collect();
    let info = build_without_content(&many, 16_384);
    let map = FileMap::new(&info);
    let started = std::time::Instant::now();
    let mut touched = 0;
    for piece in 0..map.layout().num_pieces() {
        touched += map
            .slices(
                PieceIndex::new(piece),
                0,
                16_384.min(
                    map.layout()
                        .piece_size(PieceIndex::new(piece))
                        .expect("piece"),
                ),
            )
            .expect("range")
            .count();
    }
    assert!(touched >= 20_000);
    assert!(started.elapsed().as_millis() < 500);
}
