//! Unpacks ZIP and 7z archives from anything that can be read and sought, and can go on after an
//! interruption. Nothing is written outside of the target folder, and links are left out.

use std::{
    collections::{HashMap, HashSet, VecDeque},
    fs::{self, File},
    io::{self, BufReader, Read, Seek, SeekFrom, Write},
    ops::Range,
    path::{Path, PathBuf},
    time::{Duration, Instant},
};

use crc32fast::Hasher;
use serde::{Deserialize, Serialize};
use sevenz_rust2::{Archive, BlockDecoder, Password, SIGNATURE_HEADER_SIZE};
use zip::ZipArchive;

use crate::lzma::{self, Lzma2, Snapshot};

pub const STOPPED: &str = "stopped";

/// Finished files of this size are synced. Smaller ones are too many, and are checked instead.
const SYNC_FROM: u64 = 1 << 20;

/// What an archive holds, read from its directory.
pub struct Content {
    kind: Kind,
    /// In the order they are unpacked.
    entries: Vec<Entry>,
    /// The span of `entries` that holds the data of each block. A ZIP entry is its own block.
    blocks: Vec<Range<usize>>,
}

enum Kind {
    Zip,
    SevenZip(Box<Archive>),
}

#[derive(Clone, Serialize, Deserialize)]
pub struct Entry {
    /// Relative, with "/".
    pub path: String,
    pub size: u64,
    pub crc: Option<u32>,
    /// The server's version of a file that is not in an archive.
    #[serde(default)]
    pub tag: Option<String>,
    /// The installed file that has the same content already, so this one is not written.
    #[serde(skip)]
    pub kept: Option<Kept>,
    #[serde(skip)]
    kind: EntryKind,
    #[serde(skip)]
    block: Option<usize>,
    /// Where it is in the directory of a ZIP.
    #[serde(skip)]
    index: usize,
}

/// An installed file, as it was when it was compared.
#[derive(Clone)]
pub struct Kept {
    pub path: PathBuf,
    pub size: u64,
    pub modified: u64,
}

impl Entry {
    /// A file that is not in an archive.
    pub fn plain(path: String, size: u64, tag: Option<String>) -> Self {
        Self {
            path,
            size,
            crc: None,
            tag,
            kept: None,
            kind: EntryKind::File,
            block: None,
            index: 0,
        }
    }
}

#[derive(Clone, Copy, Default, PartialEq)]
enum EntryKind {
    #[default]
    File,
    Folder,
    LeftOut,
}

/// Where to go on.
#[derive(Clone, Default, Debug, PartialEq, Serialize, Deserialize)]
pub struct Checkpoint {
    /// The first block (7z) or entry (ZIP) that is not complete.
    block: usize,
    /// How far this block got, if it can go on in the middle.
    part: Option<Part>,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Part {
    packed: u64,
    unpacked: u64,
    lzma: Snapshot,
    /// Of the current file so far.
    crc: u32,
}

pub trait Steps {
    /// Gets the position in the archive up to which it was read, and returns false to stop.
    fn progress(&mut self, packed: u64) -> bool;
    fn save(&mut self, checkpoint: &Checkpoint) -> io::Result<()>;
    fn interval(&self) -> Duration {
        Duration::from_secs(10)
    }
}

pub fn open<R: Read + Seek>(source: &mut R, is_zip: bool) -> io::Result<Content> {
    let mut source = Tracked::new(source);
    let content = if is_zip {
        open_zip(&mut source)
    } else {
        open_7z(&mut source)
    };
    content.map_err(|e| source.failed.take().unwrap_or(e))
}

fn open_zip(source: &mut impl ReadSeek) -> io::Result<Content> {
    let archive = ZipArchive::new(BufReader::new(source))?;
    let mut order = Vec::with_capacity(archive.len());
    for index in 0..archive.len() {
        order.push((archive.by_index_data(index)?.header_start(), index));
    }
    // Read from front to back.
    order.sort_unstable();
    let mut entries = Vec::new();
    for (_, index) in order {
        let entry = archive.by_index_data(index)?;
        if entry.is_symlink() {
            continue;
        }
        let (kind, size, crc) = if entry.is_dir() {
            (EntryKind::Folder, 0, None)
        } else {
            (EntryKind::File, entry.size(), Some(entry.crc32()))
        };
        entries.push(Entry {
            path: relative(&entry.name()?)?,
            size,
            crc,
            tag: None,
            kept: None,
            kind,
            block: Some(entries.len()),
            index,
        });
    }
    let blocks = (0..entries.len()).map(|i| i..i + 1).collect();
    Ok(Content {
        kind: Kind::Zip,
        entries,
        blocks,
    })
}

fn open_7z(source: &mut impl ReadSeek) -> io::Result<Content> {
    source.rewind()?;
    let archive = Archive::read(source, &Password::empty()).map_err(invalid)?;
    let mut entries = Vec::with_capacity(archive.files.len());
    let mut blocks = vec![0..0; archive.blocks.len()];
    for (index, file) in archive.files.iter().enumerate() {
        let left_out =
            file.is_anti_item || (file.has_windows_attributes && is_link(file.windows_attributes));
        let block = archive.stream_map.file_block_index[index].filter(|_| file.has_stream);
        if let Some(block) = block {
            if blocks[block].is_empty() {
                blocks[block].start = index;
            }
            blocks[block].end = index + 1;
        }
        entries.push(Entry {
            path: relative(&file.name)?,
            size: file.size,
            crc: file.has_crc.then_some(file.crc as u32),
            tag: None,
            kept: None,
            kind: match (left_out, file.is_directory) {
                (true, _) => EntryKind::LeftOut,
                (_, true) => EntryKind::Folder,
                _ => EntryKind::File,
            },
            block,
            index,
        });
    }
    // Empty files are made first, so one must not empty a file that has data.
    let with_data: HashSet<String> = entries
        .iter()
        .filter(|e| e.block.is_some())
        .map(|e| e.path.to_lowercase())
        .collect();
    for entry in &mut entries {
        if entry.block.is_none()
            && entry.kind == EntryKind::File
            && with_data.contains(&entry.path.to_lowercase())
        {
            entry.kind = EntryKind::LeftOut;
        }
    }
    Ok(Content {
        kind: Kind::SevenZip(Box::new(archive)),
        entries,
        blocks,
    })
}

impl Content {
    /// The files that get written.
    pub fn files(&self) -> impl Iterator<Item = &Entry> {
        self.all_files().filter(|e| e.kept.is_none())
    }

    /// Every file of the archive, including the ones that are kept.
    pub fn all_files(&self) -> impl Iterator<Item = &Entry> {
        self.entries.iter().filter(|e| e.kind == EntryKind::File)
    }

    /// Leaves out the files for which `installed` finds one with the same content.
    pub fn keep(&mut self, mut installed: impl FnMut(&Entry) -> Option<Kept>) {
        for entry in &mut self.entries {
            if entry.kind == EntryKind::File {
                entry.kept = installed(entry);
            }
        }
    }

    /// The files that are complete at `checkpoint`, and the one that is partly written with its
    /// length.
    pub fn done(&self, checkpoint: &Checkpoint) -> (Vec<&Entry>, Option<(&str, u64)>) {
        if *checkpoint == Checkpoint::default() {
            return (Vec::new(), None);
        }
        let position = checkpoint.part.as_ref().map_or(0, |p| p.unpacked);
        let mut offset = 0u64;
        let mut files = HashMap::new();
        let mut current = None;
        for entry in &self.entries {
            let complete = match entry.block {
                None => true,
                Some(block) if block == checkpoint.block && checkpoint.part.is_some() => {
                    let start = offset;
                    offset = offset.saturating_add(entry.size);
                    if start < position && position < offset && entry.kept.is_none() {
                        current = Some((entry.path.as_str(), position - start));
                    }
                    offset <= position
                }
                Some(block) => block < checkpoint.block,
            };
            if complete && entry.kind == EntryKind::File && entry.kept.is_none() {
                files.insert(entry.path.to_lowercase(), entry);
            }
        }
        if let Some((path, _)) = current {
            files.remove(&path.to_lowercase());
        }
        (files.into_values().collect(), current)
    }

    /// Unpacks into `target`, from `from` on. Calls `save` about every interval, and once more
    /// when it ends early because reading the source failed or because it was stopped.
    pub fn unpack<R: Read + Seek>(
        &self,
        source: &mut R,
        target: &Path,
        from: Checkpoint,
        steps: &mut dyn Steps,
    ) -> io::Result<()> {
        if from.block > self.blocks.len() {
            return Err(bad_checkpoint());
        }
        let mut source = Tracked::new(source);
        let mut run = Run {
            content: self,
            target,
            steps,
            saved: Instant::now(),
            stopped: false,
            early: Some(from.clone()),
        };
        let result = match &self.kind {
            Kind::Zip => run.zip(&mut source, from),
            Kind::SevenZip(archive) => run.seven_zip(&mut source, archive, from),
        };
        let Err(error) = result else { return Ok(()) };
        if (source.failed.is_some() || run.stopped)
            && let Some(checkpoint) = &run.early
        {
            run.steps.save(checkpoint)?;
        }
        Err(source.failed.take().unwrap_or(error))
    }
}

/// Whether the files are still as they were written. Large ones were synced, so their size is
/// enough.
pub fn is_intact<'a>(target: &Path, files: impl Iterator<Item = &'a Entry>) -> bool {
    let mut buffer = vec![0; 64 << 10];
    let mut check = |entry: &Entry| -> io::Result<bool> {
        let path = inside(target, &entry.path).ok_or_else(unsafe_name)?;
        let found = fs::metadata(&path)?;
        if !found.is_file() || found.len() != entry.size {
            return Ok(false);
        }
        let Some(crc) = entry.crc.filter(|_| entry.size < SYNC_FROM) else {
            return Ok(true);
        };
        let mut file = File::open(path)?;
        let mut hasher = Hasher::new();
        loop {
            match file.read(&mut buffer)? {
                0 => return Ok(hasher.finalize() == crc),
                length => hasher.update(&buffer[..length]),
            }
        }
    };
    let mut files = files;
    files.all(|entry| check(entry).unwrap_or(false))
}

/// One call of `unpack`.
struct Run<'a> {
    content: &'a Content,
    target: &'a Path,
    steps: &'a mut dyn Steps,
    saved: Instant,
    stopped: bool,
    /// What to save if it ends early. None if the files do not match any checkpoint.
    early: Option<Checkpoint>,
}

impl Run<'_> {
    fn path(&self, entry: &Entry) -> io::Result<PathBuf> {
        inside(self.target, &entry.path).ok_or_else(unsafe_name)
    }

    fn progress(&mut self, packed: u64) -> io::Result<()> {
        if self.steps.progress(packed) {
            return Ok(());
        }
        self.stopped = true;
        Err(io::Error::other(STOPPED))
    }

    fn is_due(&self) -> bool {
        self.saved.elapsed() >= self.steps.interval()
    }

    fn save(&mut self, checkpoint: &Checkpoint) -> io::Result<()> {
        self.steps.save(checkpoint)?;
        self.saved = Instant::now();
        Ok(())
    }

    /// Before a block or ZIP entry that starts at its beginning.
    fn begin(&mut self, block: usize) -> io::Result<()> {
        let checkpoint = Checkpoint { block, part: None };
        if self.is_due() {
            self.save(&checkpoint)?;
        }
        self.early = Some(checkpoint);
        Ok(())
    }

    fn zip(&mut self, source: &mut impl ReadSeek, from: Checkpoint) -> io::Result<()> {
        if from.part.is_some() {
            return Err(bad_checkpoint());
        }
        let content = self.content;
        let mut archive = ZipArchive::new(BufReader::new(source))?;
        for (number, entry) in content.entries.iter().enumerate().skip(from.block) {
            self.begin(number)?;
            if entry.kept.is_some() {
                continue;
            }
            let path = self.path(entry)?;
            if entry.kind == EntryKind::Folder {
                fs::create_dir_all(path)?;
                continue;
            }
            let mut data = archive.by_index(entry.index)?;
            let start = data.data_start().unwrap_or(0);
            let packed = data.compressed_size();
            write(&mut data, &path, entry.size, &mut |written| {
                self.progress(start + share(packed, written, entry.size))
            })?;
            self.progress(start + packed)?;
        }
        Ok(())
    }

    fn seven_zip(
        &mut self,
        source: &mut Tracked<impl ReadSeek>,
        archive: &Archive,
        from: Checkpoint,
    ) -> io::Result<()> {
        let content = self.content;
        let unpacked = content.entries.iter().filter(|e| e.block.is_none());
        for entry in unpacked.filter(|e| e.kept.is_none()) {
            match entry.kind {
                EntryKind::Folder => fs::create_dir_all(self.path(entry)?)?,
                EntryKind::File => write(&mut io::empty(), &self.path(entry)?, 0, &mut |_| Ok(()))?,
                EntryKind::LeftOut => {}
            }
        }
        let mut part = from.part;
        for (block, span) in content.blocks.iter().enumerate().skip(from.block) {
            let mut held = content.entries[span.clone()]
                .iter()
                .filter(|e| e.block == Some(block))
                .peekable();
            // Nothing of this block has to be written, so it is not even read.
            if held.peek().is_some() && held.all(|e| e.kept.is_some()) {
                part = None;
                self.begin(block)?;
                continue;
            }
            match part.take() {
                Some(part) => self.lzma2(source, archive, block, Some(part))?,
                None => {
                    self.begin(block)?;
                    if span.is_empty() {
                    } else if is_lzma2(archive, block) {
                        self.lzma2(source, archive, block, None)?;
                    } else {
                        self.other(source, archive, block)?;
                    }
                }
            }
        }
        // A part beyond the last block.
        if part.is_some() {
            return Err(bad_checkpoint());
        }
        Ok(())
    }

    /// A block that only the library can decode, from its start.
    fn other(
        &mut self,
        source: &mut impl ReadSeek,
        archive: &Archive,
        block: usize,
    ) -> io::Result<()> {
        let content = self.content;
        let first = archive.stream_map.block_first_pack_stream_index();
        let streams = first[block]..*first.get(block + 1).unwrap_or(&archive.pack_sizes().len());
        let start = pack_start(archive, streams.start);
        let packed: u64 = archive.pack_sizes()[streams].iter().sum();
        let unpacked = archive.blocks[block].get_unpack_size();

        let mut entries = content.entries[content.blocks[block].clone()]
            .iter()
            .filter(|e| e.block == Some(block));
        let mut before = 0;
        // The library wraps errors, so the first own one is kept here.
        let mut failure = None;
        let result = BlockDecoder::new(1, block, archive, &Password::empty(), source)
            .for_each_entries(&mut |file, data| {
                if !file.has_stream {
                    return Ok(true);
                }
                let result = match entries.next() {
                    // The next file only follows if this one is read.
                    Some(entry) if entry.kept.is_some() => {
                        io::copy(data, &mut io::sink()).map(|_| ())
                    }
                    Some(entry) if entry.kind == EntryKind::File => {
                        self.path(entry).and_then(|path| {
                            write(data, &path, entry.size, &mut |written| {
                                self.progress(start + share(packed, before + written, unpacked))
                            })
                        })
                    }
                    _ => Ok(()),
                };
                before += file.size;
                Ok(result.map_err(|e| failure = Some(e)).is_ok())
            });
        match failure {
            Some(e) => Err(e),
            None => result.map(|_| ()).map_err(invalid),
        }
    }

    /// A block of plain LZMA2, which can go on between two chunks.
    fn lzma2(
        &mut self,
        source: &mut Tracked<impl ReadSeek>,
        archive: &Archive,
        block: usize,
        part: Option<Part>,
    ) -> io::Result<()> {
        let content = self.content;
        if content.blocks.get(block).is_none_or(Range::is_empty) || !is_lzma2(archive, block) {
            return Err(bad_checkpoint());
        }
        let entries: Vec<&Entry> = content.entries[content.blocks[block].clone()]
            .iter()
            .filter(|e| e.block == Some(block))
            .collect();
        // The window is read back from the files, so all of it has to be in them.
        let mut paths = HashSet::new();
        let resumable = entries
            .iter()
            .all(|e| e.kind == EntryKind::File && paths.insert(e.path.to_lowercase()));

        let stream = archive.stream_map.block_first_pack_stream_index()[block];
        let start = pack_start(archive, stream);
        let packed_size = archive.pack_sizes()[stream];
        let size = archive.blocks[block].get_unpack_size();
        let dictionary = dictionary(archive.blocks[block].coders[0].properties())?;

        let mut output = Output {
            current: 0,
            start: 0,
            file: None,
            hasher: Hasher::new(),
            position: 0,
        };
        let mut packed = 0;
        let mut decoder = match part {
            None => Lzma2::new(dictionary, size)?,
            Some(part) => {
                if !resumable || part.unpacked > size || part.packed > packed_size {
                    return Err(bad_checkpoint());
                }
                packed = part.packed;
                output.position = part.unpacked;
                self.resume(&entries, dictionary, size, &part, &mut output)?
            }
        };

        source.seek(SeekFrom::Start(start + packed))?;
        let mut input = BufReader::new(source.take(packed_size - packed));
        loop {
            let read = match decoder.next(&mut input) {
                Ok(Some(read)) => read,
                Ok(None) => break,
                Err(e) => {
                    if input.get_ref().get_ref().failed.is_some() && resumable {
                        self.early = None;
                        self.early = Some(output.checkpoint(block, packed, &decoder)?);
                    }
                    return Err(e);
                }
            };
            for data in decoder.output() {
                output.write(self, &entries, data)?;
            }
            packed += read;
            let stopped = self.progress(start + packed);
            if resumable && (stopped.is_err() || self.is_due()) {
                self.early = None;
                let checkpoint = output.checkpoint(block, packed, &decoder)?;
                if stopped.is_ok() {
                    self.save(&checkpoint)?;
                }
                self.early = Some(checkpoint);
            }
            stopped?;
        }
        // Empty files at the end.
        output.write(self, &entries, &[])?;
        if output.position != size || output.current != entries.len() {
            return Err(invalid("the block ends early"));
        }
        Ok(())
    }

    /// Opens the decoder where `part` left off, with the current file cut to that.
    fn resume(
        &self,
        entries: &[&Entry],
        dictionary: u64,
        size: u64,
        part: &Part,
        output: &mut Output,
    ) -> io::Result<Lzma2> {
        let position = part.unpacked;
        let from = position - lzma::history_length(dictionary, size, position).min(position);
        let mut history = History::default();
        let mut start = 0;
        for (number, entry) in entries.iter().enumerate() {
            let end = start + entry.size;
            if start >= position {
                break;
            }
            if end > from {
                let skip = from.saturating_sub(start);
                let take = position.min(end) - start - skip;
                let path = match &entry.kept {
                    Some(kept) => kept.path.clone(),
                    None => self.path(entry)?,
                };
                history.files.push_back((path, skip, take));
            }
            if end <= position {
                output.current = number + 1;
                output.start = end;
            }
            start = end;
        }
        let length = position - output.start;
        if length > 0 {
            let entry = entries.get(output.current).ok_or_else(bad_checkpoint)?;
            if entry.kept.is_none() {
                let mut file = File::options()
                    .write(true)
                    .open(self.path(entry)?)
                    .map_err(|_| bad_checkpoint())?;
                if file.metadata()?.len() < length {
                    return Err(bad_checkpoint());
                }
                file.set_len(length)?;
                file.seek(SeekFrom::End(0))?;
                output.file = Some(file);
            }
            output.hasher = Hasher::new_with_initial_len(part.crc, length);
        }
        Lzma2::resume(dictionary, size, position, &part.lzma, &mut history).map_err(|e| {
            if e.kind() == io::ErrorKind::OutOfMemory {
                e
            } else {
                bad_checkpoint()
            }
        })
    }
}

/// The files of an LZMA2 block, as far as they are written.
struct Output {
    /// The file that gets the next byte, and where it starts in the block.
    current: usize,
    start: u64,
    /// Open once the first byte is there.
    file: Option<File>,
    hasher: Hasher,
    position: u64,
}

impl Output {
    fn write(&mut self, run: &Run, entries: &[&Entry], mut data: &[u8]) -> io::Result<()> {
        while let Some(entry) = entries.get(self.current) {
            let left = self.start + entry.size - self.position;
            if data.is_empty() && left > 0 {
                return Ok(());
            }
            let (now, rest) = data.split_at(left.min(data.len() as u64) as usize);
            data = rest;
            if entry.kind == EntryKind::File && entry.kept.is_none() {
                if self.file.is_none() {
                    self.file = Some(create(&run.path(entry)?)?);
                }
                if let Some(file) = &mut self.file {
                    file.write_all(now)?;
                }
            }
            self.hasher.update(now);
            self.position += now.len() as u64;
            if self.position < self.start + entry.size {
                continue;
            }
            let crc = std::mem::take(&mut self.hasher).finalize();
            if entry.crc.is_some_and(|expected| expected != crc) {
                return Err(invalid("checksum"));
            }
            if let Some(file) = self.file.take()
                && entry.size >= SYNC_FROM
            {
                file.sync_data()?;
            }
            self.current += 1;
            self.start = self.position;
        }
        if data.is_empty() {
            Ok(())
        } else {
            Err(invalid("the block is larger than its files"))
        }
    }

    /// Syncs the current file first, so that the checkpoint never claims more than is there.
    fn checkpoint(&self, block: usize, packed: u64, decoder: &Lzma2) -> io::Result<Checkpoint> {
        if let Some(file) = &self.file {
            file.sync_data()?;
        }
        Ok(Checkpoint {
            block,
            part: Some(Part {
                packed,
                unpacked: decoder.position(),
                lzma: decoder.snapshot(),
                crc: self.hasher.clone().finalize(),
            }),
        })
    }
}

/// The last bytes before a position, read back from the written files.
#[derive(Default)]
struct History {
    /// Path, bytes to skip, and bytes to take.
    files: VecDeque<(PathBuf, u64, u64)>,
    open: Option<io::Take<File>>,
}

impl Read for History {
    fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        loop {
            if let Some(file) = &mut self.open {
                let length = file.read(buffer)?;
                if length > 0 || buffer.is_empty() {
                    return Ok(length);
                }
                if file.limit() > 0 {
                    return Err(io::ErrorKind::UnexpectedEof.into());
                }
            }
            let Some((path, skip, take)) = self.files.pop_front() else {
                return Ok(0);
            };
            let mut file = File::open(path)?;
            file.seek(SeekFrom::Start(skip))?;
            self.open = Some(file.take(take));
        }
    }
}

trait ReadSeek: Read + Seek {}
impl<T: Read + Seek> ReadSeek for T {}

/// Remembers that reading the source failed, which the libraries hide.
struct Tracked<'a, R> {
    inner: &'a mut R,
    failed: Option<io::Error>,
}

impl<'a, R> Tracked<'a, R> {
    fn new(inner: &'a mut R) -> Self {
        Self {
            inner,
            failed: None,
        }
    }
}

fn note<T>(failed: &mut Option<io::Error>, result: io::Result<T>) -> io::Result<T> {
    if let Err(e) = &result
        && e.kind() != io::ErrorKind::Interrupted
    {
        *failed = Some(io::Error::new(e.kind(), e.to_string()));
    }
    result
}

impl<R: Read> Read for Tracked<'_, R> {
    fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        note(&mut self.failed, self.inner.read(buffer))
    }
}

impl<R: Seek> Seek for Tracked<'_, R> {
    fn seek(&mut self, position: SeekFrom) -> io::Result<u64> {
        note(&mut self.failed, self.inner.seek(position))
    }
}

/// A reparse point of Windows, or a link of Unix, whose mode is in the upper half.
fn is_link(attributes: u32) -> bool {
    attributes & 0x400 != 0 || (attributes & 0x8000 != 0 && attributes >> 28 == 0xA)
}

fn is_lzma2(archive: &Archive, block: usize) -> bool {
    let coders = &archive.blocks[block].coders;
    coders.len() == 1 && coders[0].encoder_method_id() == [0x21]
}

fn dictionary(properties: &[u8]) -> io::Result<u64> {
    match properties.first() {
        Some(&40) => Ok(0xFFFF_FFFF),
        Some(&p) if p < 40 => Ok((2 | u64::from(p & 1)) << (p / 2 + 11)),
        _ => Err(invalid("unknown LZMA2 property")),
    }
}

/// Where a packed stream of a 7z starts in the archive.
fn pack_start(archive: &Archive, stream: usize) -> u64 {
    SIGNATURE_HEADER_SIZE + archive.pack_pos() + archive.stream_map.pack_stream_offsets()[stream]
}

/// `part` of `whole`, applied to `size`.
fn share(size: u64, part: u64, whole: u64) -> u64 {
    (u128::from(size) * u128::from(part.min(whole)) / u128::from(whole.max(1))) as u64
}

fn create(path: &Path) -> io::Result<File> {
    if let Some(folder) = path.parent() {
        fs::create_dir_all(folder)?;
    }
    File::create(path)
}

/// `step` gets the number of bytes written so far.
fn write(
    data: &mut dyn Read,
    path: &Path,
    size: u64,
    step: &mut dyn FnMut(u64) -> io::Result<()>,
) -> io::Result<()> {
    let mut file = create(path)?;
    let mut buffer = vec![0; size.clamp(1, 256 << 10) as usize];
    let mut written = 0;
    loop {
        let length = data.read(&mut buffer)?;
        if length == 0 {
            break;
        }
        file.write_all(&buffer[..length])?;
        written += length as u64;
        step(written)?;
    }
    if written >= SYNC_FROM {
        file.sync_data()?;
    }
    Ok(())
}

fn invalid(error: impl Into<Box<dyn std::error::Error + Send + Sync>>) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, error)
}

fn bad_checkpoint() -> io::Error {
    invalid("checkpoint")
}

fn unsafe_name() -> io::Error {
    invalid("unsafe name in the archive")
}

/// The name as it is written below the target folder.
pub fn relative(name: &str) -> io::Result<String> {
    let path = inside(Path::new(""), name).ok_or_else(unsafe_name)?;
    let parts: Vec<_> = path.iter().map(|part| part.to_string_lossy()).collect();
    Ok(parts.join("/"))
}

/// The place of a file in `root`. Names come from archives and servers, so they may not lead out of it.
pub fn inside(root: &Path, name: &str) -> Option<PathBuf> {
    let mut path = root.to_path_buf();
    let mut is_empty = true;
    for part in name.trim_end_matches(['/', '\\']).split(['/', '\\']) {
        match part {
            "." => continue,
            "" | ".." => return None,
            // Windows drops them, so ".. " would lead out as well.
            _ if part.ends_with(['.', ' ']) || is_device(part) => return None,
            // "C:" would be a drive, and "a.txt:b" a hidden stream.
            _ if part.contains(':') || part.contains(char::is_control) => return None,
            _ => path.push(part),
        }
        is_empty = false;
    }
    (!is_empty).then_some(path)
}

/// Names that Windows takes for a device, whatever the ending.
pub fn is_device(name: &str) -> bool {
    let stem = name.split('.').next().unwrap_or(name);
    let stem = stem.trim_end_matches(' ').to_ascii_uppercase();
    match stem.as_str() {
        "CON" | "PRN" | "AUX" | "NUL" | "CONIN$" | "CONOUT$" => true,
        _ => stem
            .strip_prefix("COM")
            .or_else(|| stem.strip_prefix("LPT"))
            .is_some_and(|n| {
                let mut n = n.chars();
                matches!(n.next(), Some('0'..='9' | '¹' | '²' | '³')) && n.next().is_none()
            }),
    }
}

#[cfg(test)]
pub mod tests {
    use super::*;
    use std::io::Cursor;

    pub fn zip(files: &[(&str, &[u8])]) -> Vec<u8> {
        let mut writer = zip::ZipWriter::new(Cursor::new(Vec::new()));
        for (name, bytes) in files {
            writer
                .start_file(*name, zip::write::SimpleFileOptions::default())
                .unwrap();
            writer.write_all(bytes).unwrap();
        }
        writer.finish().unwrap().into_inner()
    }

    fn folder(name: &str) -> PathBuf {
        let path = std::env::temp_dir().join(format!("archieve-{}-{name}", std::process::id()));
        fs::create_dir_all(&path).unwrap();
        path
    }

    #[test]
    fn names_never_lead_out_of_the_folder() {
        let root = Path::new("root");
        assert_eq!(
            inside(root, r"bin\a/b.exe").unwrap(),
            root.join("bin").join("a").join("b.exe")
        );
        assert_eq!(inside(root, "./data/").unwrap(), root.join("data"));
        for wrong in [
            "",
            ".",
            "..",
            "/etc",
            "a/../../b",
            r"\\nas\x",
            "C:/x",
            "a:b",
            "a//b",
            "a\0",
            "a/.. /b",
            "...",
            "a./b",
            "b ",
            "CON",
            "a/nul.txt",
            "Com1",
            "com0",
            "COM¹",
            "lpt².txt",
            "Lpt³",
            "lpt9.tar.gz",
            "aux .c",
            "conin$",
            "CONOUT$",
        ] {
            assert_eq!(inside(root, wrong), None, "{wrong:?}");
        }
        for fine in ["console", "com10", "com⁴", "nullable.txt", ".hidden"] {
            assert_eq!(inside(root, fine), Some(root.join(fine)), "{fine}");
        }
    }

    /// The same bytes as the script that made the fixtures.
    fn noise(mut x: u32, length: usize) -> Vec<u8> {
        (0..length)
            .map(|_| {
                x ^= x << 13;
                x ^= x >> 17;
                x ^= x << 5;
                x as u8
            })
            .collect()
    }

    fn pattern(seed: u32, length: usize) -> Vec<u8> {
        let block = noise(seed, 3000);
        let mut out = Vec::with_capacity(length + block.len());
        for i in 0.. {
            if out.len() >= length {
                break;
            }
            if i % 700 == 699 {
                out.extend(block.iter().map(|v| v ^ i as u8));
            } else {
                out.extend_from_slice(&block);
            }
        }
        out.truncate(length);
        out
    }

    fn program(seed: u32, length: usize) -> Vec<u8> {
        let mut block = noise(seed, 600);
        for i in (0..590).step_by(16) {
            let (low, high) = (block[i + 1], block[i + 2] & 3);
            block[i..i + 5].copy_from_slice(&[0xE8, low, high, 0, 0]);
        }
        block.iter().copied().cycle().take(length).collect()
    }

    type Files = Vec<(&'static str, Vec<u8>)>;

    /// One solid LZMA2 block of several chunks, with folders and an empty file.
    const SOLID: &[u8] = include_bytes!("../tests/solid.7z");

    fn solid_files() -> Files {
        vec![
            ("a/one.bin", pattern(1, 5_000_000)),
            ("b.bin", pattern(2, 20_000)),
            ("c/three.bin", pattern(3, 7_000_000)),
            ("d.txt", b"vier\n".to_vec()),
            ("e.empty", Vec::new()),
        ]
    }

    /// Three blocks: LZMA2, Delta with LZMA2, and BCJ2.
    const MIXED: &[u8] = include_bytes!("../tests/mixed.7z");

    fn mixed_files() -> Files {
        vec![
            ("data.bin", pattern(6, 3_000_000)),
            ("more.dat", pattern(7, 10_000)),
            ("lib.dll", program(5, 100_000)),
            ("game.exe", program(4, 200_000)),
        ]
    }

    /// "a.txt", a link to it, and "z.txt" in one block.
    const LINK: &[u8] = include_bytes!("../tests/link.7z");

    fn zip_files() -> Files {
        vec![
            ("one.bin", noise(8, 30_000)),
            ("sub/two.bin", pattern(9, 1_500_000)),
            ("three.txt", b"drei".to_vec()),
            ("empty", Vec::new()),
            ("four.bin", noise(10, 20_000)),
        ]
    }

    fn zipped(files: &Files) -> Vec<u8> {
        let files: Vec<_> = files.iter().map(|(n, b)| (*n, b.as_slice())).collect();
        zip(&files)
    }

    /// A source that fails when it gets to `fail`, and notes where it was read first.
    struct Flaky<'a> {
        inner: Cursor<&'a [u8]>,
        fail: Range<u64>,
        lowest: u64,
    }

    impl<'a> Flaky<'a> {
        fn new(bytes: &'a [u8], fail: Range<u64>) -> Self {
            Self {
                inner: Cursor::new(bytes),
                fail,
                lowest: u64::MAX,
            }
        }
    }

    impl Read for Flaky<'_> {
        fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
            let position = self.inner.position();
            let mut length = buffer.len();
            if self.fail.contains(&position) {
                return Err(io::ErrorKind::ConnectionReset.into());
            } else if position < self.fail.start {
                length = length.min((self.fail.start - position).try_into().unwrap_or(length));
            }
            self.lowest = self.lowest.min(position);
            self.inner.read(&mut buffer[..length])
        }
    }

    impl Seek for Flaky<'_> {
        fn seek(&mut self, position: SeekFrom) -> io::Result<u64> {
            self.inner.seek(position)
        }
    }

    const NEVER: Range<u64> = u64::MAX..u64::MAX;

    struct Record {
        saves: Vec<Checkpoint>,
        positions: Vec<u64>,
        stop_at: u64,
        interval: Duration,
    }

    impl Default for Record {
        fn default() -> Self {
            Self {
                saves: Vec::new(),
                positions: Vec::new(),
                stop_at: u64::MAX,
                interval: Duration::from_secs(600),
            }
        }
    }

    impl Steps for Record {
        fn progress(&mut self, packed: u64) -> bool {
            self.positions.push(packed);
            packed < self.stop_at
        }

        fn save(&mut self, checkpoint: &Checkpoint) -> io::Result<()> {
            self.saves.push(checkpoint.clone());
            Ok(())
        }

        fn interval(&self) -> Duration {
            self.interval
        }
    }

    /// An empty folder, gone when dropped.
    struct Folder(PathBuf);

    impl Folder {
        fn new(name: &str) -> Self {
            let path = folder(name);
            fs::remove_dir_all(&path).unwrap();
            Self(path)
        }
    }

    impl Drop for Folder {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }

    fn content(bytes: &[u8], is_zip: bool) -> Content {
        open(&mut Cursor::new(bytes), is_zip).unwrap()
    }

    fn run(
        bytes: &[u8],
        content: &Content,
        target: &Path,
        from: Checkpoint,
        record: &mut Record,
    ) -> io::Result<()> {
        content.unpack(&mut Cursor::new(bytes), target, from, record)
    }

    fn check(target: &Path, files: &Files) {
        for (name, bytes) in files {
            let found = fs::read(target.join(name)).unwrap();
            assert!(found == *bytes, "{name} differs");
        }
    }

    fn round_trip(checkpoint: &Checkpoint) -> Checkpoint {
        let json = serde_json::to_string(checkpoint).unwrap();
        serde_json::from_str(&json).unwrap()
    }

    /// Where the packed data is.
    fn data_of(bytes: &[u8], content: &Content) -> Range<u64> {
        match &content.kind {
            Kind::SevenZip(archive) => {
                let start = pack_start(archive, 0);
                start..start + archive.pack_sizes().iter().sum::<u64>()
            }
            Kind::Zip => {
                0..ZipArchive::new(Cursor::new(bytes))
                    .unwrap()
                    .central_directory_start()
            }
        }
    }

    /// Breaks the source at each of `breaks` in turn, going on in between, and then finishes.
    /// Returns the checkpoints of the breaks.
    fn broken(
        name: &str,
        bytes: &[u8],
        is_zip: bool,
        files: &Files,
        breaks: &[u64],
    ) -> Vec<Checkpoint> {
        let folder = Folder::new(name);
        let content = content(bytes, is_zip);
        let end = data_of(bytes, &content).end;
        let mut from = Checkpoint::default();
        let mut found = Vec::new();
        for &at in breaks.iter().chain([&u64::MAX]) {
            // A ZIP is read from its directory at the end again, which may reach into the data.
            let fail = match at {
                u64::MAX => NEVER,
                _ if is_zip => at..at + 1,
                _ => at..end,
            };
            let mut source = Flaky::new(bytes, fail);
            let mut record = Record::default();
            let before = from.clone();
            let result = content.unpack(&mut source, &folder.0, from, &mut record);
            if !is_zip && let (Some(part), Kind::SevenZip(archive)) = (&before.part, &content.kind)
            {
                let stream = archive.stream_map.block_first_pack_stream_index()[before.block];
                assert!(source.lowest >= pack_start(archive, stream) + part.packed);
            }
            if at == u64::MAX {
                result.unwrap();
                break;
            }
            assert_eq!(result.unwrap_err().kind(), io::ErrorKind::ConnectionReset);
            assert_eq!(record.saves.len(), 1);
            from = round_trip(&record.saves[0]);
            assert_eq!(from, record.saves[0]);
            let (done, current) = content.done(&from);
            assert!(is_intact(&folder.0, done.into_iter()));
            if let Some((path, length)) = current {
                assert!(fs::metadata(folder.0.join(path)).unwrap().len() >= length);
            }
            found.push(from.clone());
        }
        check(&folder.0, files);
        assert!(is_intact(&folder.0, content.files()));
        found
    }

    #[test]
    fn whole_archives_are_unpacked() {
        for (name, bytes, is_zip, files) in [
            ("solid", SOLID.to_vec(), false, solid_files()),
            ("mixed", MIXED.to_vec(), false, mixed_files()),
            ("zipped", zipped(&zip_files()), true, zip_files()),
        ] {
            let folder = Folder::new(name);
            let content = content(&bytes, is_zip);
            let size: u64 = files.iter().map(|(_, b)| b.len() as u64).sum();
            assert_eq!(content.files().map(|f| f.size).sum::<u64>(), size);
            let mut record = Record::default();
            run(
                &bytes,
                &content,
                &folder.0,
                Checkpoint::default(),
                &mut record,
            )
            .unwrap();
            check(&folder.0, &files);
            assert!(record.saves.is_empty());
            assert!(record.positions.is_sorted(), "{name}");
            assert!(is_intact(&folder.0, content.files()));
            if name == "solid" {
                assert!(folder.0.join("dir/empty").is_dir());
                assert!(record.positions.len() >= 5, "too few chunks");
            }
        }
    }

    #[test]
    fn a_solid_block_goes_on_after_breaks() {
        let content = content(SOLID, false);
        let data = data_of(SOLID, &content);
        let step = (data.end - data.start) / 10;
        let mut parts = 0;
        for i in 0..10 {
            let found = broken(
                "breaks",
                SOLID,
                false,
                &solid_files(),
                &[data.start + i * step],
            );
            parts += usize::from(found[0].part.as_ref().is_some_and(|p| p.unpacked > 0));
        }
        assert!(parts >= 5, "{parts}");
    }

    #[test]
    fn breaks_can_follow_each_other() {
        for (name, bytes, is_zip, files) in [
            ("chain-solid", SOLID.to_vec(), false, solid_files()),
            ("chain-mixed", MIXED.to_vec(), false, mixed_files()),
            ("chain-zip", zipped(&zip_files()), true, zip_files()),
        ] {
            let data = data_of(&bytes, &content(&bytes, is_zip));
            let length = data.end - data.start;
            let breaks: Vec<u64> = [1, 3, 5, 5, 8, 9, 10]
                .iter()
                .map(|tenth| data.start + length * tenth / 10 - 1)
                .collect();
            let found = broken(name, &bytes, is_zip, &files, &breaks);
            let last = found.last().unwrap();
            assert!(last.block > 0 || last.part.is_some(), "{name}: {last:?}");
        }
    }

    #[test]
    fn it_stops_and_goes_on() {
        for (name, bytes, is_zip, files) in [
            ("stop-solid", SOLID.to_vec(), false, solid_files()),
            ("stop-mixed", MIXED.to_vec(), false, mixed_files()),
            ("stop-zip", zipped(&zip_files()), true, zip_files()),
        ] {
            let folder = Folder::new(name);
            let content = content(&bytes, is_zip);
            let data = data_of(&bytes, &content);
            let mut record = Record {
                stop_at: data.start + (data.end - data.start) / 2,
                interval: Duration::ZERO,
                ..Record::default()
            };
            let from = Checkpoint::default();
            let stopped = run(&bytes, &content, &folder.0, from, &mut record).unwrap_err();
            assert_eq!(stopped.to_string(), STOPPED);
            let from = round_trip(record.saves.last().unwrap());
            run(&bytes, &content, &folder.0, from, &mut Record::default()).unwrap();
            check(&folder.0, &files);
        }
    }

    #[test]
    fn changed_files_are_noticed() {
        let folder = Folder::new("changed");
        let content = content(SOLID, false);
        let from = Checkpoint::default();
        assert!(content.done(&from).0.is_empty());
        run(SOLID, &content, &folder.0, from, &mut Record::default()).unwrap();
        let end = Checkpoint {
            block: 1,
            part: None,
        };
        let (done, current) = content.done(&end);
        assert_eq!((done.len(), current), (5, None));

        fs::write(folder.0.join("d.txt"), b"vieR\n").unwrap();
        assert!(!is_intact(&folder.0, content.files()));
        fs::write(folder.0.join("d.txt"), b"vier\n").unwrap();
        assert!(is_intact(&folder.0, content.files()));
        fs::write(folder.0.join("a/one.bin"), b"short").unwrap();
        assert!(!is_intact(&folder.0, content.files()));
        fs::remove_file(folder.0.join("a/one.bin")).unwrap();
        assert!(!is_intact(&folder.0, content.files()));
    }

    #[test]
    fn damaged_checkpoints_are_refused() {
        let folder = Folder::new("damaged");
        let content = content(SOLID, false);
        let data = data_of(SOLID, &content);
        let mut record = Record {
            stop_at: data.start + (data.end - data.start) / 2,
            ..Record::default()
        };
        let from = Checkpoint::default();
        run(SOLID, &content, &folder.0, from, &mut record).unwrap_err();
        let good = record.saves.pop().unwrap();
        let refused = |bytes, content: &Content, from| {
            let error = run(bytes, content, &folder.0, from, &mut Record::default()).unwrap_err();
            assert_eq!(error.kind(), io::ErrorKind::InvalidData);
            assert_eq!(error.to_string(), "checkpoint");
        };
        let changed = |change: &dyn Fn(&mut Checkpoint)| {
            let mut checkpoint = good.clone();
            change(&mut checkpoint);
            checkpoint
        };
        refused(SOLID, &content, changed(&|c| c.block = 7));
        refused(SOLID, &content, changed(&|c| c.block = 1));
        refused(SOLID, &content, changed(&|c| part(c).unpacked = u64::MAX));
        refused(SOLID, &content, changed(&|c| part(c).packed = u64::MAX));
        let zip = zipped(&zip_files());
        refused(&zip, &self::content(&zip, true), good.clone());
        // Delta can only start at the beginning.
        refused(
            MIXED,
            &self::content(MIXED, false),
            changed(&|c| c.block = 1),
        );

        let (_, current) = content.done(&good);
        let (path, length) = current.unwrap();
        let path = folder.0.join(path);
        File::options()
            .write(true)
            .open(&path)
            .unwrap()
            .set_len(length - 1)
            .unwrap();
        refused(SOLID, &content, good.clone());
        fs::remove_file(path).unwrap();
        refused(SOLID, &content, good.clone());
    }

    fn part(checkpoint: &mut Checkpoint) -> &mut Part {
        checkpoint.part.as_mut().unwrap()
    }

    /// Changes the header of a 7z that is not compressed, and makes its checksums fit again.
    fn patched(bytes: &[u8], from: &[u8], to: &[u8]) -> Vec<u8> {
        let mut bytes = bytes.to_vec();
        let word = |b: &[u8]| u64::from_le_bytes(b.try_into().unwrap()) as usize;
        let header = 32 + word(&bytes[12..20])..;
        let at = header.start
            + bytes[header.clone()]
                .windows(from.len())
                .position(|w| w == from)
                .unwrap();
        bytes[at..at + to.len()].copy_from_slice(to);
        let crc = crc32fast::hash(&bytes[header]);
        bytes[28..32].copy_from_slice(&crc.to_le_bytes());
        let crc = crc32fast::hash(&bytes[12..32]);
        bytes[8..12].copy_from_slice(&crc.to_le_bytes());
        bytes
    }

    #[test]
    fn wrong_checksums_are_noticed() {
        let folder = Folder::new("crc");
        let crc = crc32fast::hash(&solid_files()[1].1).to_le_bytes();
        let bytes = patched(SOLID, &crc, &[!crc[0]]);
        let content = content(&bytes, false);
        let mut record = Record::default();
        let from = Checkpoint::default();
        let error = run(&bytes, &content, &folder.0, from, &mut record).unwrap_err();
        assert_eq!(error.kind(), io::ErrorKind::InvalidData);
        assert_eq!(error.to_string(), "checksum");
        assert!(record.saves.is_empty());
    }

    #[test]
    fn nothing_is_saved_when_writing_fails() {
        for (name, bytes, is_zip, blocked) in [
            ("full-solid", SOLID.to_vec(), false, "c/three.bin"),
            ("full-mixed", MIXED.to_vec(), false, "game.exe"),
            ("full-zip", zipped(&zip_files()), true, "three.txt"),
        ] {
            let folder = Folder::new(name);
            fs::create_dir_all(folder.0.join(blocked)).unwrap();
            let content = content(&bytes, is_zip);
            let mut record = Record::default();
            let from = Checkpoint::default();
            assert!(run(&bytes, &content, &folder.0, from, &mut record).is_err());
            assert!(record.saves.is_empty(), "{name}");
        }
    }

    #[test]
    fn links_are_left_out() {
        let folder = Folder::new("link");
        let content = content(LINK, false);
        assert_eq!(content.files().count(), 2);
        let mut record = Record {
            stop_at: 0,
            ..Record::default()
        };
        let from = Checkpoint::default();
        run(LINK, &content, &folder.0, from, &mut record).unwrap_err();
        // The window would lack the link, so only whole blocks count.
        assert_eq!(record.saves, [Checkpoint::default()]);

        let from = Checkpoint::default();
        run(LINK, &content, &folder.0, from, &mut Record::default()).unwrap();
        check(
            &folder.0,
            &vec![("a.txt", b"eins\n".to_vec()), ("z.txt", b"zwei\n".to_vec())],
        );
        assert!(fs::symlink_metadata(folder.0.join("link")).is_err());

        let mut writer = zip::ZipWriter::new(Cursor::new(Vec::new()));
        let options = zip::write::SimpleFileOptions::default();
        writer.add_symlink("link", "a.txt", options).unwrap();
        let bytes = writer.finish().unwrap().into_inner();
        let content = self::content(&bytes, true);
        assert_eq!(content.files().count(), 0);
        let from = Checkpoint::default();
        run(&bytes, &content, &folder.0, from, &mut Record::default()).unwrap();
        assert!(fs::symlink_metadata(folder.0.join("link")).is_err());
    }

    #[test]
    fn evil_names_are_refused_before_anything_is_written() {
        let utf16 = |s: &str| {
            s.encode_utf16()
                .flat_map(u16::to_le_bytes)
                .collect::<Vec<_>>()
        };
        let seven = patched(SOLID, &utf16("d.txt"), &utf16("../xx"));
        let zip = zip(&[("a.txt", b"x"), ("../boese.txt", b"x")]);
        for (bytes, is_zip) in [(seven, false), (zip, true)] {
            let error = open(&mut Cursor::new(bytes), is_zip).err().unwrap();
            assert_eq!(error.kind(), io::ErrorKind::InvalidData);
        }
    }

    /// Made with 7-Zip: "a.txt" and "b/c.txt", both with LZMA2.
    const SEVEN_ZIP: &[u8] = include_bytes!("../tests/two-files.7z");

    #[test]
    fn small_and_damaged_7z_archives() {
        let folder = Folder::new("7z");
        let content = content(SEVEN_ZIP, false);
        let from = Checkpoint::default();
        run(SEVEN_ZIP, &content, &folder.0, from, &mut Record::default()).unwrap();
        assert_eq!(fs::read(folder.0.join("a.txt")).unwrap(), b"eins\n");
        assert_eq!(fs::read(folder.0.join("b/c.txt")).unwrap(), b"zwei\n");

        let mut damaged = SEVEN_ZIP.to_vec();
        damaged[36] ^= 0xFF;
        let from = Checkpoint::default();
        assert!(run(&damaged, &content, &folder.0, from, &mut Record::default()).is_err());
    }
}
