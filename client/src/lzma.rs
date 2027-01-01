//! LZMA2 decoder, written after the LZMA specification of Igor Pavlov. Its state can be saved
//! between two chunks, so that an interrupted installation goes on in the middle of a solid block.

use serde::{Deserialize, Serialize};
use std::io::{self, Read};

/// The most a chunk can unpack to.
const CHUNK: u64 = 1 << 21;
/// Room for a chunk's packed data (64 KiB at most). Twice as much, so that damaged data can run
/// over its end for one symbol and the index still only needs a mask.
const PACKED: usize = 1 << 17;

const STATES: usize = 12;
const HALF: u16 = 1024;
const TOP: u32 = 1 << 24;
/// Number of literal probabilities per context. The arrays are larger, to mask the index.
const LITERALS: usize = 0x300;

/// Everything but the dictionary, which is the output itself.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Snapshot {
    /// The property byte (lc, lp, pb). None: the next LZMA chunk has to bring one.
    props: Option<u8>,
    state: u8,
    reps: [u32; 4],
    probabilities: Vec<u16>,
    dictionary_reset: bool,
    /// Bytes of output since the last dictionary reset.
    since_reset: u64,
}

pub struct Lzma2 {
    window: Window,
    model: Box<Model>,
    packed: Box<[u8; PACKED]>,
    props: Option<Props>,
    state: usize,
    reps: [u32; 4],
    dictionary_reset: bool,
    since_reset: u64,
    position: u64,
    unpacked: u64,
    /// Where the output of the last chunk is in the window.
    last: (usize, usize),
    /// A damaged chunk leaves the state half changed.
    failed: bool,
}

/// min(dictionary, unpacked, position), i.e. what resume needs.
pub fn history_length(dictionary: u64, unpacked: u64, position: u64) -> u64 {
    dictionary.min(unpacked).min(position)
}

impl Lzma2 {
    /// `dictionary`: bytes from the archive's property; `unpacked`: size of the whole stream.
    pub fn new(dictionary: u64, unpacked: u64) -> io::Result<Self> {
        Ok(Self {
            window: Window::new(dictionary, unpacked)?,
            model: Box::new(Model::new()),
            packed: Box::new([0; PACKED]),
            props: None,
            state: 0,
            reps: [0; 4],
            dictionary_reset: false,
            since_reset: 0,
            position: 0,
            unpacked,
            last: (0, 0),
            failed: false,
        })
    }

    /// Goes on after `position` bytes of output. `history` yields exactly the last
    /// history_length(..) bytes before it.
    pub fn resume(
        dictionary: u64,
        unpacked: u64,
        position: u64,
        snapshot: &Snapshot,
        history: &mut dyn Read,
    ) -> io::Result<Self> {
        let s = snapshot;
        let props = match s.props {
            Some(byte) => Some(Props::new(byte)?),
            None => None,
        };
        // No match reaches further back than this, so neither do the remembered distances.
        let reach = s.since_reset.min(dictionary).min(unpacked);
        let probabilities = props.map_or(0, |p| p.probabilities());
        let valid = position <= unpacked
            && s.since_reset <= position
            && (s.dictionary_reset || (position == 0 && props.is_none()))
            && usize::from(s.state) < STATES
            && s.probabilities.len() == probabilities
            && s.probabilities.iter().all(|p| (1..2048).contains(p))
            && (props.is_none() || s.reps.iter().all(|&r| r == 0 || u64::from(r) < reach));
        if !valid {
            return Err(invalid("damaged snapshot"));
        }

        let mut decoder = Self::new(dictionary, unpacked)?;
        if props.is_some() {
            decoder.model.load(&s.probabilities);
        }
        decoder.props = props;
        decoder.state = usize::from(s.state);
        decoder.reps = s.reps;
        decoder.dictionary_reset = s.dictionary_reset;
        decoder.since_reset = s.since_reset;
        decoder.position = position;
        let length = history_length(dictionary, unpacked, position);
        decoder.window.fill(length, history)?;
        Ok(decoder)
    }

    pub fn snapshot(&self) -> Snapshot {
        Snapshot {
            props: self.props.map(|p| p.byte),
            state: self.state as u8,
            reps: self.reps,
            probabilities: self
                .props
                .map_or_else(Vec::new, |p| self.model.save(p.probabilities())),
            dictionary_reset: self.dictionary_reset,
            since_reset: self.since_reset,
        }
    }

    /// Bytes of output so far.
    pub fn position(&self) -> u64 {
        self.position
    }

    /// Reads one chunk completely and only then decodes it. Returns the number of bytes consumed,
    /// or None at the end marker. If reading fails, the state is as before the call.
    pub fn next(&mut self, input: &mut dyn Read) -> io::Result<Option<u64>> {
        if self.failed {
            return Err(invalid("the stream is damaged"));
        }
        let mut header = [0; 6];
        input.read_exact(&mut header[..1])?;
        let control = header[0];
        match control {
            0 => {
                self.last = (0, 0);
                Ok(None)
            }
            1 | 2 => {
                input.read_exact(&mut header[1..3])?;
                let size = usize::from(u16::from_be_bytes([header[1], header[2]])) + 1;
                input.read_exact(&mut self.packed[..size])?;
                if control == 2 && !self.dictionary_reset {
                    return Err(invalid("no dictionary reset at the start"));
                }
                self.check_size(size)?;
                if control == 1 {
                    self.dictionary_reset = true;
                    self.since_reset = 0;
                    self.props = None;
                }
                let start = self.window.prepare(size);
                self.window.write(&self.packed[..size]);
                self.advance(start, size);
                Ok(Some(3 + size as u64))
            }
            0x80.. => {
                let length = if control >= 0xC0 { 6 } else { 5 };
                input.read_exact(&mut header[1..length])?;
                let size = (usize::from(control & 0x1F) << 16)
                    + usize::from(u16::from_be_bytes([header[1], header[2]]))
                    + 1;
                let packed = usize::from(u16::from_be_bytes([header[3], header[4]])) + 1;
                input.read_exact(&mut self.packed[..packed])?;
                if control < 0xE0 && !self.dictionary_reset {
                    return Err(invalid("no dictionary reset at the start"));
                }
                let props = if control >= 0xC0 {
                    Props::new(header[5])?
                } else {
                    self.props.ok_or_else(|| invalid("no properties"))?
                };
                self.check_size(size)?;
                self.failed = true;
                self.last = (0, 0);
                if control >= 0xE0 {
                    self.dictionary_reset = true;
                    self.since_reset = 0;
                }
                if control >= 0xA0 {
                    self.model.reset();
                    self.state = 0;
                    self.reps = [0; 4];
                }
                self.props = Some(props);
                let start = self.window.prepare(size);
                self.decode(props, size, packed)?;
                self.advance(start, size);
                self.failed = false;
                Ok(Some((length + packed) as u64))
            }
            _ => Err(invalid("unknown chunk")),
        }
    }

    /// What the last next() has decoded; two slices, as the window is a ring.
    pub fn output(&self) -> [&[u8]; 2] {
        let (start, length) = self.last;
        let bytes = &self.window.bytes;
        let first = length.min(self.window.size - start);
        if first == 0 {
            return [&[], &[]];
        }
        [&bytes[start..start + first], &bytes[..length - first]]
    }

    fn check_size(&self, size: usize) -> io::Result<()> {
        if size as u64 > self.unpacked - self.position {
            return Err(invalid("more data than announced"));
        }
        Ok(())
    }

    fn advance(&mut self, start: usize, size: usize) {
        self.last = (start, size);
        self.position += size as u64;
        self.since_reset += size as u64;
    }

    /// Decodes an LZMA chunk of `size` bytes from the first `packed` bytes of the buffer.
    fn decode(&mut self, props: Props, size: usize, packed: usize) -> io::Result<()> {
        let mut rc = RangeDecoder::new(&self.packed, packed)?;
        let Model {
            is_match,
            is_rep,
            is_rep_g0,
            is_rep_g1,
            is_rep_g2,
            is_rep0_long,
            pos_slot,
            spec_pos,
            align,
            length,
            rep_length,
            literal,
        } = &mut *self.model;
        let Window {
            bytes,
            size: ring,
            next,
            limit,
        } = &mut self.window;
        let window = bytes.as_mut_slice();
        let (ring, limit) = (*ring, *limit);

        let lc = u32::from(props.lc);
        let lp_mask = (1u32 << props.lp) - 1;
        let pb_mask = (1usize << props.pb) - 1;
        let mut state = self.state;
        let [mut rep0, mut rep1, mut rep2, mut rep3] = self.reps;
        let mut pos = *next;
        let before = self.since_reset;
        let mut done = 0;
        let mut previous = match before {
            0 => 0,
            _ => {
                let last = if pos == 0 { ring } else { pos } - 1;
                window.get(last).copied().unwrap_or(0)
            }
        };

        while done < size {
            if rc.pos > packed {
                return Err(invalid("chunk too short"));
            }
            let processed = before + done as u64;
            let pos_state = processed as usize & pb_mask;
            let context = (state << 4) + pos_state;

            if rc.bit(&mut is_match[context & 0xFF]) == 0 {
                let high = u32::from(previous) >> (8 - lc);
                let select = ((processed as u32 & lp_mask) << lc) + high;
                let probs = &mut literal[select as usize & 15];
                let mut symbol = 1;
                if state < 7 {
                    while symbol < 0x100 {
                        symbol = (symbol << 1) | rc.even_bit(&mut probs[symbol & 0xFF]);
                    }
                    state = if state < 4 { 0 } else { state - 3 };
                } else {
                    // The byte at the last distance helps to guess this one.
                    if u64::from(rep0) >= processed.min(limit) {
                        return Err(invalid("distance too far"));
                    }
                    let distance = rep0 as usize + 1;
                    let from = if pos >= distance {
                        pos - distance
                    } else {
                        pos + ring - distance
                    };
                    let mut matched = usize::from(window[from]);
                    let mut offset = 0x100;
                    while symbol < 0x100 {
                        matched <<= 1;
                        let match_bit = offset & matched;
                        let index = (offset + match_bit + symbol) & 0x3FF;
                        let bit = rc.even_bit(&mut probs[index]);
                        symbol = (symbol << 1) | bit;
                        offset &= if bit == 0 { !matched } else { matched };
                    }
                    state = if state < 10 { state - 3 } else { state - 6 };
                }
                previous = symbol as u8;
                window[pos] = previous;
                pos += 1;
                if pos == ring {
                    pos = 0;
                }
                done += 1;
                continue;
            }

            let len;
            if rc.bit(&mut is_rep[state]) == 0 {
                (rep3, rep2, rep1) = (rep2, rep1, rep0);
                len = rc.length(length, pos_state);
                state = if state < 7 { 7 } else { 10 };
                rep0 = rc.distance(len, pos_slot, spec_pos, align);
            } else {
                if rc.bit(&mut is_rep_g0[state]) == 0 {
                    if rc.bit(&mut is_rep0_long[context & 0xFF]) == 0 {
                        // One byte from the last distance.
                        if u64::from(rep0) >= processed.min(limit) {
                            return Err(invalid("distance too far"));
                        }
                        let distance = rep0 as usize + 1;
                        let from = if pos >= distance {
                            pos - distance
                        } else {
                            pos + ring - distance
                        };
                        previous = window[from];
                        window[pos] = previous;
                        pos += 1;
                        if pos == ring {
                            pos = 0;
                        }
                        done += 1;
                        state = if state < 7 { 9 } else { 11 };
                        continue;
                    }
                } else {
                    let distance;
                    if rc.bit(&mut is_rep_g1[state]) == 0 {
                        distance = rep1;
                    } else {
                        if rc.bit(&mut is_rep_g2[state]) == 0 {
                            distance = rep2;
                        } else {
                            distance = rep3;
                            rep3 = rep2;
                        }
                        rep2 = rep1;
                    }
                    rep1 = rep0;
                    rep0 = distance;
                }
                len = rc.length(rep_length, pos_state);
                state = if state < 7 { 8 } else { 11 };
            }

            let len = len + 2;
            // This also catches the end marker (distance 0xFFFFFFFF), which LZMA2 does not have.
            if u64::from(rep0) >= processed.min(limit) || rep0 == u32::MAX {
                return Err(invalid("distance too far"));
            }
            if len > size - done {
                return Err(invalid("match too long"));
            }
            previous = copy_match(window, ring, pos, rep0 as usize + 1, len);
            pos += len;
            if pos >= ring {
                pos -= ring;
            }
            done += len;
        }

        rc.normalize();
        if rc.pos != packed || rc.code != 0 {
            return Err(invalid("chunk does not end where it should"));
        }
        *next = pos;
        self.state = state;
        self.reps = [rep0, rep1, rep2, rep3];
        Ok(())
    }
}

/// Copies `len` bytes from `distance` back to `pos` and returns the last one. `window` is as long
/// as the ring whenever one of the two ranges reaches its end.
#[inline(always)]
fn copy_match(window: &mut [u8], ring: usize, pos: usize, distance: usize, len: usize) -> u8 {
    let from = if pos >= distance {
        pos - distance
    } else {
        pos + ring - distance
    };
    if pos + len <= window.len() && from + len <= window.len() {
        if distance >= len {
            window.copy_within(from..from + len, pos);
        } else if distance == 1 {
            let byte = window[from];
            window[pos..pos + len].fill(byte);
        } else {
            // Overlapping: what has been copied is copied again, twice as much each time.
            let mut done = 0;
            while done < len {
                let step = (distance + done).min(len - done);
                window.copy_within(from..from + step, pos + done);
                done += step;
            }
        }
        window[pos + len - 1]
    } else {
        let (mut from, mut to, mut byte) = (from, pos, 0);
        for _ in 0..len {
            byte = window[from];
            window[to] = byte;
            from += 1;
            if from == ring {
                from = 0;
            }
            to += 1;
            if to == ring {
                to = 0;
            }
        }
        byte
    }
}

/// The output as a ring. Only as much of it is initialised (and so really in memory) as has been
/// written.
struct Window {
    bytes: Vec<u8>,
    size: usize,
    /// Where the next byte goes.
    next: usize,
    /// The largest distance a match may have.
    limit: u64,
}

impl Window {
    fn new(dictionary: u64, unpacked: u64) -> io::Result<Self> {
        let limit = dictionary.min(unpacked);
        // The output of the last chunk has to fit, even with a small dictionary.
        let size = limit.max(unpacked.min(CHUNK)).max(1);
        let out_of_memory = || io::Error::from(io::ErrorKind::OutOfMemory);
        let size = usize::try_from(size).map_err(|_| out_of_memory())?;
        let mut bytes = Vec::new();
        bytes.try_reserve_exact(size).map_err(|_| out_of_memory())?;
        Ok(Self {
            bytes,
            size,
            next: 0,
            limit,
        })
    }

    /// Fills an empty window with `length` (<= size) bytes of earlier output.
    fn fill(&mut self, length: u64, history: &mut dyn Read) -> io::Result<()> {
        let length = length as usize;
        while self.bytes.len() < length {
            let start = self.bytes.len();
            self.bytes.resize(length.min(start + (1 << 20)), 0);
            history.read_exact(&mut self.bytes[start..])?;
        }
        self.next = length % self.size;
        Ok(())
    }

    /// Makes room for a chunk of `length` bytes and returns where it starts.
    fn prepare(&mut self, length: usize) -> usize {
        let end = self.size.min(self.next + length);
        if self.bytes.len() < end {
            self.bytes.resize(end, 0);
        }
        self.next
    }

    /// Appends bytes, for which there has to be room.
    fn write(&mut self, data: &[u8]) {
        let first = data.len().min(self.size - self.next);
        self.bytes[self.next..self.next + first].copy_from_slice(&data[..first]);
        self.bytes[..data.len() - first].copy_from_slice(&data[first..]);
        self.next = (self.next + data.len()) % self.size;
    }
}

#[derive(Clone, Copy)]
struct Props {
    byte: u8,
    lc: u8,
    lp: u8,
    pb: u8,
}

impl Props {
    fn new(byte: u8) -> io::Result<Self> {
        let (lc, lp, pb) = (byte % 9, byte / 9 % 5, byte / 45);
        // LZMA2 allows no more than four context bits for literals.
        if pb > 4 || lc + lp > 4 {
            return Err(invalid("wrong properties"));
        }
        Ok(Self { byte, lc, lp, pb })
    }

    /// How many probabilities are in use.
    fn probabilities(self) -> usize {
        Model::FIXED + (LITERALS << (self.lc + self.lp))
    }
}

struct LengthModel {
    choice: [u16; 2],
    low: [[u16; 8]; 16],
    mid: [[u16; 8]; 16],
    high: [u16; 256],
}

struct Model {
    is_match: [u16; 256],
    is_rep: [u16; STATES],
    is_rep_g0: [u16; STATES],
    is_rep_g1: [u16; STATES],
    is_rep_g2: [u16; STATES],
    is_rep0_long: [u16; 256],
    pos_slot: [[u16; 64]; 4],
    spec_pos: [u16; 128],
    align: [u16; 16],
    length: LengthModel,
    rep_length: LengthModel,
    literal: [[u16; 0x400]; 16],
}

impl Model {
    const FIXED: usize = 2 * 256 + 4 * STATES + 4 * 64 + 128 + 16 + 2 * (2 + 2 * 128 + 256);

    fn new() -> Self {
        let length = || LengthModel {
            choice: [HALF; 2],
            low: [[HALF; 8]; 16],
            mid: [[HALF; 8]; 16],
            high: [HALF; 256],
        };
        Self {
            is_match: [HALF; 256],
            is_rep: [HALF; STATES],
            is_rep_g0: [HALF; STATES],
            is_rep_g1: [HALF; STATES],
            is_rep_g2: [HALF; STATES],
            is_rep0_long: [HALF; 256],
            pos_slot: [[HALF; 64]; 4],
            spec_pos: [HALF; 128],
            align: [HALF; 16],
            length: length(),
            rep_length: length(),
            literal: [[HALF; 0x400]; 16],
        }
    }

    fn reset(&mut self) {
        for table in self.tables() {
            table.fill(HALF);
        }
        self.literal.as_flattened_mut().fill(HALF);
    }

    fn tables(&mut self) -> [&mut [u16]; 17] {
        let (a, b) = (&mut self.length, &mut self.rep_length);
        [
            &mut self.is_match,
            &mut self.is_rep,
            &mut self.is_rep_g0,
            &mut self.is_rep_g1,
            &mut self.is_rep_g2,
            &mut self.is_rep0_long,
            self.pos_slot.as_flattened_mut(),
            &mut self.spec_pos,
            &mut self.align,
            &mut a.choice,
            a.low.as_flattened_mut(),
            a.mid.as_flattened_mut(),
            &mut a.high,
            &mut b.choice,
            b.low.as_flattened_mut(),
            b.mid.as_flattened_mut(),
            &mut b.high,
        ]
    }

    /// The first `length` probabilities; `length` is Props::probabilities().
    fn save(&self, length: usize) -> Vec<u16> {
        let (a, b) = (&self.length, &self.rep_length);
        let fixed: [&[u16]; 17] = [
            &self.is_match,
            &self.is_rep,
            &self.is_rep_g0,
            &self.is_rep_g1,
            &self.is_rep_g2,
            &self.is_rep0_long,
            self.pos_slot.as_flattened(),
            &self.spec_pos,
            &self.align,
            &a.choice,
            a.low.as_flattened(),
            a.mid.as_flattened(),
            &a.high,
            &b.choice,
            b.low.as_flattened(),
            b.mid.as_flattened(),
            &b.high,
        ];
        let mut all = Vec::with_capacity(length);
        for table in fixed {
            all.extend_from_slice(table);
        }
        for context in &self.literal {
            if all.len() < length {
                all.extend_from_slice(&context[..LITERALS]);
            }
        }
        all
    }

    /// `probabilities` has the length of Props::probabilities().
    fn load(&mut self, mut probabilities: &[u16]) {
        for table in self.tables() {
            let (head, tail) = probabilities.split_at(table.len());
            table.copy_from_slice(head);
            probabilities = tail;
        }
        for (context, saved) in self
            .literal
            .iter_mut()
            .zip(probabilities.as_chunks::<LITERALS>().0)
        {
            context[..LITERALS].copy_from_slice(saved);
        }
    }
}

struct RangeDecoder<'a> {
    data: &'a [u8; PACKED],
    pos: usize,
    range: u32,
    code: u32,
}

impl<'a> RangeDecoder<'a> {
    fn new(data: &'a [u8; PACKED], length: usize) -> io::Result<Self> {
        if length < 5 || data[0] != 0 {
            return Err(invalid("wrong start of a chunk"));
        }
        Ok(Self {
            data,
            pos: 5,
            range: u32::MAX,
            code: u32::from_be_bytes([data[1], data[2], data[3], data[4]]),
        })
    }

    #[inline(always)]
    fn normalize(&mut self) {
        if self.range < TOP {
            self.range <<= 8;
            self.code = (self.code << 8) | u32::from(self.data[self.pos & (PACKED - 1)]);
            self.pos += 1;
        }
    }

    #[inline(always)]
    fn bit(&mut self, probability: &mut u16) -> usize {
        self.normalize();
        let p = u32::from(*probability);
        let bound = (self.range >> 11) * p;
        if self.code < bound {
            self.range = bound;
            *probability = (p + ((2048 - p) >> 5)) as u16;
            0
        } else {
            self.range -= bound;
            self.code -= bound;
            *probability = (p - (p >> 5)) as u16;
            1
        }
    }

    /// Like bit(), but without a branch: for bits that cannot be guessed.
    #[inline(always)]
    fn even_bit(&mut self, probability: &mut u16) -> usize {
        self.normalize();
        let p = u32::from(*probability);
        let bound = (self.range >> 11) * p;
        let one = self.code >= bound;
        let mask = 0u32.wrapping_sub(u32::from(one));
        self.code -= bound & mask;
        self.range = bound.wrapping_add((self.range - bound).wrapping_sub(bound) & mask);
        let (up, down) = (p + ((2048 - p) >> 5), p - (p >> 5));
        *probability = (up ^ ((up ^ down) & mask)) as u16;
        usize::from(one)
    }

    /// A bit tree of `N` leaves, highest bit first.
    #[inline(always)]
    fn tree<const N: usize>(&mut self, probs: &mut [u16; N]) -> usize {
        let mut symbol = 1;
        while symbol < N {
            symbol = (symbol << 1) | self.even_bit(&mut probs[symbol & (N - 1)]);
        }
        symbol - N
    }

    /// A bit tree of `bits` bits, lowest bit first, starting behind `base`.
    #[inline(always)]
    fn reverse<const N: usize>(&mut self, probs: &mut [u16; N], base: usize, bits: u32) -> u32 {
        let mut node = 1;
        let mut value = 0;
        for i in 0..bits {
            let bit = self.even_bit(&mut probs[(base + node) & (N - 1)]);
            node = (node << 1) | bit;
            value |= (bit as u32) << i;
        }
        value
    }

    /// The length of a match, minus 2.
    #[inline(always)]
    fn length(&mut self, model: &mut LengthModel, pos_state: usize) -> usize {
        if self.bit(&mut model.choice[0]) == 0 {
            self.tree(&mut model.low[pos_state & 15])
        } else if self.bit(&mut model.choice[1]) == 0 {
            8 + self.tree(&mut model.mid[pos_state & 15])
        } else {
            16 + self.tree(&mut model.high)
        }
    }

    /// The distance of a new match, minus 1. `len` is the length minus 2.
    #[inline(always)]
    fn distance(
        &mut self,
        len: usize,
        pos_slot: &mut [[u16; 64]; 4],
        spec_pos: &mut [u16; 128],
        align: &mut [u16; 16],
    ) -> u32 {
        let slot = self.tree(&mut pos_slot[len.min(3)]) as u32;
        if slot < 4 {
            return slot;
        }
        let bits = (slot >> 1) - 1;
        let base = (2 | (slot & 1)) << bits;
        if slot < 14 {
            return base + self.reverse(spec_pos, (base - slot) as usize, bits);
        }
        let mut direct = 0u32;
        for _ in 4..bits {
            self.normalize();
            self.range >>= 1;
            self.code = self.code.wrapping_sub(self.range);
            let borrow = 0u32.wrapping_sub(self.code >> 31);
            self.code = self.code.wrapping_add(self.range & borrow);
            direct = (direct << 1).wrapping_add(borrow.wrapping_add(1));
        }
        base.wrapping_add(direct << 4)
            .wrapping_add(self.reverse(align, 0, 4))
    }
}

fn invalid(what: &str) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, format!("LZMA2: {what}"))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::ErrorKind;

    /// Made with 7-Zip from content(MIXED): LZMA2:d=64k. The data of the uncompressed chunks,
    /// which is just a part of the content, is left out to keep the file small.
    const MIXED_STREAM: &[u8] = include_bytes!("../tests/lzma2-mixed.bin");
    /// Made with 7-Zip from content(PROPS): LZMA2:d=1m:lc=1:lp=2:pb=0, left out in the same way.
    const PROPS_STREAM: &[u8] = include_bytes!("../tests/lzma2-props.bin");

    /// Lengths of stretches, in turn text and noise.
    const MIXED: &[usize] = &[2_095_000, 147_000, 2_900_000];
    const PROPS: &[usize] = &[60_000];

    /// Text that compresses very well, and noise that does not at all.
    fn content(stretches: &[usize]) -> Vec<u8> {
        let mut seed = 0x2545_F491_4F6C_DD1D_u64;
        let mut random = move || {
            seed ^= seed << 13;
            seed ^= seed >> 7;
            seed ^= seed << 17;
            seed
        };
        let words = [
            "game", "save", "level", "the", "of", "texture", "sound", "0", "=", "\n",
        ];
        let mut page = Vec::new();
        while page.len() < 5000 {
            page.extend_from_slice(words[random() as usize % words.len()].as_bytes());
            page.push(b' ');
        }
        let mut all = Vec::new();
        for (index, &length) in stretches.iter().enumerate() {
            let end = all.len() + length;
            while all.len() < end {
                if index % 2 == 0 {
                    let from = random() as usize % 1000;
                    all.extend_from_slice(&page[from..from + 4000]);
                    all.extend_from_slice(format!("#{}", random() % 100_000).as_bytes());
                } else {
                    all.extend_from_slice(&random().to_le_bytes());
                }
            }
            all.truncate(end);
        }
        all
    }

    /// Puts the data of the uncompressed chunks back in.
    fn complete(mut stripped: &[u8], content: &[u8]) -> Vec<u8> {
        let mut stream = Vec::new();
        let mut position = 0;
        while stripped[0] != 0 {
            let control = stripped[0];
            let low = usize::from(u16::from_be_bytes([stripped[1], stripped[2]])) + 1;
            let (length, size) = match control {
                1 | 2 => (3, low),
                _ => {
                    let packed = usize::from(u16::from_be_bytes([stripped[3], stripped[4]])) + 1;
                    let header = if control >= 0xC0 { 6 } else { 5 };
                    (header + packed, (usize::from(control & 0x1F) << 16) + low)
                }
            };
            stream.extend_from_slice(&stripped[..length]);
            if control < 0x80 {
                stream.extend_from_slice(&content[position..position + size]);
            }
            stripped = &stripped[length..];
            position += size;
        }
        stream.push(0);
        assert_eq!(position, content.len());
        stream
    }

    fn mixed() -> (Vec<u8>, Vec<u8>) {
        let content = content(MIXED);
        (complete(MIXED_STREAM, &content), content)
    }

    fn props() -> (Vec<u8>, Vec<u8>) {
        let content = content(PROPS);
        (complete(PROPS_STREAM, &content), content)
    }

    fn decode(decoder: &mut Lzma2, mut stream: &[u8]) -> io::Result<Vec<u8>> {
        let mut output = Vec::new();
        while decoder.next(&mut stream)?.is_some() {
            output.extend(decoder.output().concat());
        }
        Ok(output)
    }

    fn decode_all(stream: &[u8], dictionary: u64, unpacked: usize) -> io::Result<Vec<u8>> {
        decode(&mut Lzma2::new(dictionary, unpacked as u64)?, stream)
    }

    #[test]
    fn decodes_like_7_zip() {
        for (stream, content, dictionary) in [
            (mixed().0, mixed().1, 64 << 10),
            (props().0, props().1, 1 << 20),
        ] {
            let mut decoder = Lzma2::new(dictionary, content.len() as u64).unwrap();
            let mut input = &stream[..];
            let (mut output, mut consumed) = (Vec::new(), 0);
            while let Some(read) = decoder.next(&mut input).unwrap() {
                consumed += read;
                output.extend(decoder.output().concat());
                assert_eq!(decoder.position(), output.len() as u64);
            }
            assert!(output == content);
            assert_eq!(consumed + 1, stream.len() as u64);
            assert_eq!(decoder.output().concat(), b"");
        }
    }

    #[test]
    fn a_small_dictionary_wraps_around() {
        let (stream, content) = mixed();
        let mut decoder = Lzma2::new(64 << 10, content.len() as u64).unwrap();
        let mut input = &stream[..];
        let (mut position, mut split) = (0, 0);
        while decoder.next(&mut input).unwrap().is_some() {
            for part in decoder.output() {
                assert!(part == &content[position..position + part.len()]);
                position += part.len();
            }
            split += usize::from(!decoder.output()[1].is_empty());
        }
        assert_eq!(position, content.len());
        assert!(split > 0);
        // The stream reaches further back than this dictionary would allow.
        let error = decode_all(&stream, 4096, content.len()).unwrap_err();
        assert_eq!(error.kind(), ErrorKind::InvalidData);
    }

    #[test]
    fn goes_on_after_every_chunk() {
        let (stream, content) = mixed();
        let (dictionary, unpacked) = (64 << 10, content.len() as u64);
        let mut decoder = Lzma2::new(dictionary, unpacked).unwrap();
        let mut input = &stream[..];
        let mut position = 0;
        let mut controls = Vec::new();
        loop {
            controls.push(input[0]);
            if decoder.next(&mut input).unwrap().is_none() {
                break;
            }
            let output = decoder.output().concat();
            assert!(output == content[position..position + output.len()]);
            position += output.len();

            let saved = serde_json::to_string(&decoder.snapshot()).unwrap();
            let snapshot: Snapshot = serde_json::from_str(&saved).unwrap();
            assert_eq!(snapshot, decoder.snapshot());
            let length = history_length(dictionary, unpacked, position as u64) as usize;
            let mut history = &content[position - length..position];
            decoder = Lzma2::resume(
                dictionary,
                unpacked,
                position as u64,
                &snapshot,
                &mut history,
            )
            .unwrap();
            assert!(history.is_empty());
        }
        assert_eq!(position, content.len());
        // An uncompressed chunk followed by one that goes on with the old state.
        assert!(
            controls
                .windows(2)
                .any(|c| c[0] == 2 && (0x80..0xA0).contains(&c[1])),
            "{controls:x?}"
        );
    }

    #[test]
    fn dictionary_resets_start_afresh() {
        let (first, mut content) = props();
        // Two uncompressed chunks, then the stream again, all with their own resets.
        let mut stream = first[..first.len() - 1].to_vec();
        stream.extend_from_slice(&[1, 0, 2, b'a', b'b', b'c', 2, 0, 0, b'd']);
        stream.extend_from_slice(&first);
        content.extend_from_slice(b"abcd");
        content.extend(props().1);
        let output = decode_all(&stream, 1 << 20, content.len()).unwrap();
        assert!(output == content);

        // After an uncompressed chunk that resets, properties are due.
        let wrong = [1, 0, 0, b'a', 0xA0, 0, 0, 0, 4, 0, 0, 0, 0, 0, 0];
        let error = decode_all(&wrong, 1 << 20, 100).unwrap_err();
        assert_eq!(error.kind(), ErrorKind::InvalidData);
        // And a stream has to start with a reset.
        let error = decode_all(&[2, 0, 0, b'a', 0], 1 << 20, 100).unwrap_err();
        assert_eq!(error.kind(), ErrorKind::InvalidData);
    }

    /// Yields `left` bytes and then fails.
    struct Broken<'a> {
        data: &'a [u8],
        left: usize,
    }

    impl Read for Broken<'_> {
        fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
            if self.left == 0 {
                return Err(ErrorKind::ConnectionReset.into());
            }
            let length = buffer.len().min(self.left).min(1000);
            let length = self.data.read(&mut buffer[..length])?;
            self.left -= length;
            Ok(length)
        }
    }

    #[test]
    fn a_failed_read_changes_nothing() {
        let (stream, content) = mixed();
        let mut decoder = Lzma2::new(64 << 10, content.len() as u64).unwrap();
        let mut offset = 0;
        let mut output = Vec::new();
        loop {
            let before = (decoder.snapshot(), decoder.position());
            let mut length = None;
            for left in [0, 1, 2, 4, 5, 6, 100] {
                let mut broken = Broken {
                    data: &stream[offset..],
                    left,
                };
                match decoder.next(&mut broken) {
                    Err(e) => {
                        assert_eq!(e.kind(), ErrorKind::ConnectionReset);
                        assert!((decoder.snapshot(), decoder.position()) == before);
                    }
                    // The chunk was shorter than that.
                    Ok(read) => {
                        length = Some(read);
                        break;
                    }
                }
            }
            let length = length.unwrap_or_else(|| decoder.next(&mut &stream[offset..]).unwrap());
            let Some(length) = length else { break };
            offset += length as usize;
            output.extend(decoder.output().concat());
        }
        assert!(output == content);

        for cut in [0, 1, 4, 7, stream.len() - 1] {
            let error = decode_all(&stream[..cut], 64 << 10, content.len()).unwrap_err();
            assert_eq!(error.kind(), ErrorKind::UnexpectedEof, "{cut}");
        }
    }

    #[test]
    fn damaged_data_never_panics() {
        let (stream, content) = props();
        let mut wrong = 0;
        for i in 0..600 {
            let mut damaged = stream.clone();
            // The headers first, then all over the stream.
            let at = if i < 8 { i } else { i * 131 % stream.len() };
            damaged[at] ^= [0xFF, 0x01, 0x80, 0x20][i % 4];
            match decode_all(&damaged, 1 << 20, content.len()) {
                Ok(output) => wrong += usize::from(output != content),
                Err(e) => {
                    assert!(
                        matches!(e.kind(), ErrorKind::InvalidData | ErrorKind::UnexpectedEof),
                        "{e}"
                    );
                    wrong += 1;
                }
            }
        }
        assert!(wrong > 500, "{wrong}");

        // More output than announced.
        let error = decode_all(&stream, 1 << 20, content.len() - 1).unwrap_err();
        assert_eq!(error.kind(), ErrorKind::InvalidData);
    }

    #[test]
    fn damaged_snapshots_are_rejected() {
        let (stream, content) = props();
        let unpacked = content.len() as u64;
        let mut decoder = Lzma2::new(1 << 20, unpacked).unwrap();
        decode(&mut decoder, &stream).unwrap();
        let good = decoder.snapshot();
        let resume = |snapshot: &Snapshot, position| {
            let mut history = &content[..];
            Lzma2::resume(1 << 20, unpacked, position, snapshot, &mut history).map(|_| ())
        };
        resume(&good, unpacked).unwrap();

        let damages: [fn(&mut Snapshot); 9] = [
            |s| s.props = Some(225),
            |s| s.props = Some(8),
            |s| s.props = None,
            |s| s.state = 12,
            |s| s.reps[2] = u32::MAX,
            |s| s.probabilities.truncate(100),
            |s| s.probabilities[7] = 2048,
            |s| s.dictionary_reset = false,
            |s| s.since_reset = u64::MAX,
        ];
        for (i, damage) in damages.iter().enumerate() {
            let mut snapshot = good.clone();
            damage(&mut snapshot);
            let error = resume(&snapshot, unpacked).unwrap_err();
            assert_eq!(error.kind(), ErrorKind::InvalidData, "{i}");
        }
        let error = resume(&good, unpacked + 1).unwrap_err();
        assert_eq!(error.kind(), ErrorKind::InvalidData);
        let mut history = &content[..10];
        let short = Lzma2::resume(1 << 20, unpacked, unpacked, &good, &mut history);
        assert_eq!(short.err().unwrap().kind(), ErrorKind::UnexpectedEof);
    }

    #[test]
    fn a_window_that_does_not_fit_is_an_error() {
        let error = Lzma2::new(u64::MAX, u64::MAX).err().unwrap();
        assert_eq!(error.kind(), ErrorKind::OutOfMemory);
        assert_eq!(history_length(100, 50, 70), 50);
        assert_eq!(history_length(10, 50, 70), 10);
    }
}
