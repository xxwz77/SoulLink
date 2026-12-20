//! Text and bitmap MS-RDPECLIP client. Each native worker owns one connection.
//! The host checks authorization and focus on every callback. No clipboard data
//! is cached here, including while waiting for a format list acknowledgement.
use std::sync::Mutex;

use ironrdp_svc::pdu::gcc::{ChannelName, ChannelOptions};
use ironrdp_svc::pdu::PduResult;
use ironrdp_svc::{ChannelFlags, SvcClientProcessor, SvcMessage, SvcProcessor};

const MONITOR_READY: u16 = 1;
const FORMAT_LIST: u16 = 2;
const LIST_RESPONSE: u16 = 3;
const DATA_REQUEST: u16 = 4;
const DATA_RESPONSE: u16 = 5;
const CAPS: u16 = 7;
const RESPONSE_OK: u16 = 1;
const RESPONSE_FAIL: u16 = 2;
const ASCII_NAMES: u16 = 4;
const LONG_NAMES: u32 = 2;
const UNICODE: u32 = 13;
const DIB: u32 = 8;
const MAX_TEXT: usize = 1024 * 1024;
const MAX_DIB: usize = 16 * 1024 * 1024;
const HAS_TEXT: u64 = 1 << 32;
const HAS_DIB: u64 = 1 << 33;

fn format_bit(format: u32) -> Option<u64> {
    match format {
        UNICODE => Some(HAS_TEXT),
        DIB => Some(HAS_DIB),
        _ => None,
    }
}

fn valid_size(format: u32, len: usize) -> bool {
    match format {
        UNICODE => len <= MAX_TEXT && len % 2 == 0,
        DIB => (40..=MAX_DIB).contains(&len),
        _ => false,
    }
}

type Sequence = extern "C" fn() -> u64;
type Read = extern "C" fn(u32, u32, *mut u8, u32) -> i32;
type Write = extern "C" fn(u32, u32, *const u8, u32) -> u32;

#[derive(Debug)]
struct Callbacks {
    sequence: Sequence,
    read: Read,
    write: Write,
}

enum Registration {
    Empty,
    Armed(Callbacks),
    Consumed,
}

static REGISTRATION: Mutex<Registration> = Mutex::new(Registration::Empty);

#[unsafe(no_mangle)]
pub extern "C" fn sl_native_clipboard_v1() -> u32 {
    1
}

/// Registers callbacks for the next connection only. The worker keeps them
/// alive until native teardown. Sequence returns zero when inactive, otherwise
/// the Win32 sequence in the low DWORD plus HAS_TEXT and/or HAS_DIB.
/// The host validates DIB structure and rechecks the expected sequence with
/// the clipboard open. Lengths count bytes (UTF-16LE excludes NUL). Read
/// with null/0 queries size. Errors return -1 from read, 0 from write.
/// Write returns the new sequence. Pointers are callback-scoped.
#[unsafe(no_mangle)]
pub extern "C" fn sl_native_clipboard_init_v1(
    sequence: Option<Sequence>,
    read: Option<Read>,
    write: Option<Write>,
) -> i32 {
    let (Some(sequence), Some(read), Some(write)) = (sequence, read, write) else {
        return 0;
    };
    let Ok(mut slot) = REGISTRATION.lock() else { return 0 };
    if !matches!(*slot, Registration::Empty) {
        return 0;
    }
    *slot = Registration::Armed(Callbacks { sequence, read, write });
    1
}

#[derive(Debug)]
struct Request {
    sequence: u32,
    format: u32,
}

#[derive(Debug, Default)]
struct Transfer {
    // Do not pipeline requests. CLIPRDR responses carry no request ID.
    in_flight: bool,
    expected: Option<Request>,
    queued: Option<Request>,
}

#[derive(Debug)]
pub(crate) struct Clipboard {
    host: Callbacks,
    long_names: bool,
    ready: bool,
    observed: u64,
    offered: u32,
    awaiting_ack: bool,
    remote: Transfer,
}

ironrdp_core::impl_as_any!(Clipboard);
impl SvcClientProcessor for Clipboard {}

impl Clipboard {
    pub(crate) fn new() -> Option<Self> {
        let mut slot = REGISTRATION.lock().ok()?;
        if !matches!(*slot, Registration::Armed(_)) {
            return None;
        }
        let Registration::Armed(host) = std::mem::replace(&mut *slot, Registration::Consumed)
        else { return None };
        Some(Self::with_host(host))
    }

    fn with_host(host: Callbacks) -> Self {
        Self {
            host,
            long_names: false,
            ready: false,
            observed: 0,
            offered: 0,
            awaiting_ack: false,
            remote: Transfer::default(),
        }
    }

    pub(crate) fn active(&self) -> bool {
        let state = (self.host.sequence)();
        state as u32 != 0 && state >> 34 == 0
    }

    fn state(&mut self) -> u64 {
        let state = (self.host.sequence)();
        if state as u32 == 0 || state >> 34 != 0 {
            if self.offered != 0 {
                self.observed = 0;
                self.offered = 0;
            }
            self.remote.expected = None;
            self.remote.queued = None;
            return 0;
        }
        state
    }

    pub(crate) fn poll(&mut self) -> Vec<SvcMessage> {
        if !self.ready {
            return vec![];
        }
        let state = self.state();
        if state == 0 || state == self.observed || self.awaiting_ack {
            return vec![];
        }
        vec![self.advertise(state)]
    }

    fn advertise(&mut self, state: u64) -> SvcMessage {
        self.observed = state;
        self.remote.expected = None;
        self.remote.queued = None;
        self.awaiting_ack = true;
        self.offered = if state & (HAS_TEXT | HAS_DIB) != 0 { state as u32 } else { 0 };
        let stride = if self.long_names { 6 } else { 36 };
        let mut formats = [0u8; 72];
        let mut len = 0;
        for (flag, id) in [(HAS_DIB, DIB), (HAS_TEXT, UNICODE)] {
            if state & flag != 0 {
                formats[len..len + 4].copy_from_slice(&id.to_le_bytes());
                len += stride;
            }
        }
        message(FORMAT_LIST, 0, &formats[..len])
    }

    fn serve(&mut self, format: u32) -> Option<SvcMessage> {
        let bit = format_bit(format)?;
        let sequence = self.offered;
        let announced = self.observed;
        if sequence == 0 || self.awaiting_ack || announced & bit == 0 || self.state() != announced {
            return None;
        }
        let read = self.host.read;
        let len = usize::try_from(read(sequence, format, std::ptr::null_mut(), 0)).ok()?;
        if !valid_size(format, len) || self.state() != announced {
            return None;
        }
        // Read straight into the final PDU. The terminator stays zero-filled.
        let size = if format == UNICODE { len + 2 } else { len };
        let mut packet = header(DATA_RESPONSE, RESPONSE_OK, size);
        packet.resize(8 + size, 0);
        if len != 0 && read(sequence, format, packet[8..].as_mut_ptr(), len as u32) != len as i32 {
            return None;
        }
        if format == UNICODE && !valid_text(&packet[8..8 + len]) {
            return None;
        }
        if self.state() != announced {
            return None;
        }
        Some(SvcMessage::from(packet).with_flags(ChannelFlags::SHOW_PROTOCOL))
    }

    fn request(&mut self, request: Request) -> SvcMessage {
        let out = message(DATA_REQUEST, 0, &request.format.to_le_bytes());
        self.remote.in_flight = true;
        self.remote.expected = Some(request);
        out
    }

    fn remote_formats(&mut self, format: Option<u32>) -> Vec<SvcMessage> {
        let mut out = vec![message(LIST_RESPONSE, RESPONSE_OK, &[])];
        self.remote.expected = None;
        self.remote.queued = None;
        let state = self.state();
        if state == 0 || (self.observed != 0 && self.observed != state) {
            // A local copy not yet published takes precedence.
            return out;
        }
        self.observed = state;
        self.offered = 0;
        if let Some(format) = format {
            let request = Request { sequence: state as u32, format };
            if self.remote.in_flight {
                self.remote.queued = Some(request);
            } else {
                out.push(self.request(request));
            }
        }
        out
    }

    fn receive(&mut self, data: Option<&[u8]>) -> Vec<SvcMessage> {
        let transfer = std::mem::take(&mut self.remote);
        if !transfer.in_flight {
            return vec![];
        }
        let now = self.state() as u32;
        if let Some(next) = transfer.queued.filter(|r| r.sequence == now) {
            return vec![self.request(next)];
        }
        if let Some(request) = transfer.expected.filter(|r| r.sequence == now) {
            let format = request.format;
            if let Some(bytes) = data.and_then(|d| decode_data(format, d)) {
                let seq = (self.host.write)(now, format, bytes.as_ptr(), bytes.len() as u32);
                if seq != 0 {
                    self.observed = u64::from(seq) | format_bit(format).unwrap_or(0);
                    // Win32 can synthesize additional formats on write.
                    let actual = self.state();
                    if actual as u32 == seq {
                        self.observed = actual;
                    }
                }
            }
        }
        vec![]
    }
}

impl SvcProcessor for Clipboard {
    fn channel_name(&self) -> ChannelName {
        ChannelName::from_static(b"cliprdr\0")
    }

    fn channel_options(&self) -> ChannelOptions {
        ChannelOptions::INITIALIZED | ChannelOptions::ENCRYPT_RDP | ChannelOptions::SHOW_PROTOCOL
    }

    fn process(&mut self, payload: &[u8]) -> PduResult<Vec<SvcMessage>> {
        let Some(header) = payload.get(..8) else { return Ok(vec![]) };
        let kind = u16::from_le_bytes([header[0], header[1]]);
        let flags = u16::from_le_bytes([header[2], header[3]]);
        let len = u32::from_le_bytes([header[4], header[5], header[6], header[7]]) as usize;
        // MS-RDPECLIP Appendix A <1>: older Windows can append four padding bytes.
        let tail = &payload[8..];
        let data = match tail.len().checked_sub(len) {
            Some(0 | 4) if len <= MAX_DIB => Some(&tail[..len]),
            _ => None,
        };
        if !self.ready {
            if kind == CAPS && flags == 0 {
                self.long_names = data.and_then(server_long_names).unwrap_or(false);
            } else if kind == MONITOR_READY && flags == 0 && data == Some(&[][..]) {
                self.ready = true;
                let mut caps = [1u8, 0, 0, 0, 1, 0, 12, 0, 2, 0, 0, 0, 0, 0, 0, 0];
                if self.long_names {
                    caps[12..].copy_from_slice(&LONG_NAMES.to_le_bytes());
                }
                let state = self.state();
                return Ok(vec![message(CAPS, 0, &caps), self.advertise(state)]);
            }
            return Ok(vec![]);
        }
        Ok(match kind {
            FORMAT_LIST => {
                match data.and_then(|d| advertised_format(d, self.long_names, flags)) {
                    Some(format) => self.remote_formats(format),
                    None => vec![message(LIST_RESPONSE, RESPONSE_FAIL, &[])],
                }
            }
            LIST_RESPONSE if self.awaiting_ack => {
                self.awaiting_ack = false;
                if flags != RESPONSE_OK || data != Some(&[][..]) {
                    self.offered = 0;
                }
                self.poll()
            }
            DATA_REQUEST => {
                let reply = if flags == 0 {
                    data.and_then(|d| d.try_into().ok()).and_then(|id| self.serve(u32::from_le_bytes(id)))
                } else {
                    None
                };
                vec![reply.unwrap_or_else(|| message(DATA_RESPONSE, RESPONSE_FAIL, &[]))]
            }
            DATA_RESPONSE => self.receive(data.filter(|_| flags == RESPONSE_OK)),
            _ => vec![],
        })
    }
}

fn header(kind: u16, flags: u16, len: usize) -> Vec<u8> {
    let mut bytes = Vec::with_capacity(8 + len);
    bytes.extend_from_slice(&kind.to_le_bytes());
    bytes.extend_from_slice(&flags.to_le_bytes());
    bytes.extend_from_slice(&(len as u32).to_le_bytes());
    bytes
}

fn message(kind: u16, flags: u16, data: &[u8]) -> SvcMessage {
    let mut bytes = header(kind, flags, data.len());
    bytes.extend_from_slice(data);
    SvcMessage::from(bytes).with_flags(ChannelFlags::SHOW_PROTOCOL)
}

fn server_long_names(data: &[u8]) -> Option<bool> {
    let mut sets = data.get(4..)?;
    let count = u16::from_le_bytes([data[0], data[1]]);
    let mut long = None;
    for _ in 0..count {
        let header = sets.get(..4)?;
        let size = u16::from_le_bytes([header[2], header[3]]) as usize;
        let cap = sets.get(4..size)?;
        if header[..2] == [1, 0] {
            if cap.len() != 8 || long.is_some() {
                return None;
            }
            long = Some(cap[4] & LONG_NAMES as u8 != 0);
        }
        sets = &sets[size..];
    }
    if sets.is_empty() { long } else { None }
}

fn advertised_format(mut data: &[u8], long: bool, flags: u16) -> Option<Option<u32>> {
    if flags != 0 && (long || flags != ASCII_NAMES) {
        return None;
    }
    let mut found = None;
    while !data.is_empty() {
        let id = u32::from_le_bytes(data.get(..4)?.try_into().ok()?);
        if id == DIB || (id == UNICODE && found.is_none()) {
            found = Some(id);
        }
        if long {
            let name = &data[4..];
            let end = name.chunks_exact(2).position(|unit| unit == [0, 0])?;
            data = &name[(end + 1) * 2..];
        } else {
            data = data.get(36..)?;
        }
    }
    Some(found)
}

fn valid_text(bytes: &[u8]) -> bool {
    let units = bytes.chunks_exact(2).map(|b| u16::from_le_bytes([b[0], b[1]]));
    char::decode_utf16(units).all(|ch| matches!(ch, Ok(c) if c != '\0'))
}

fn decode_data(format: u32, bytes: &[u8]) -> Option<&[u8]> {
    if format == DIB {
        return valid_size(format, bytes.len()).then_some(bytes);
    }
    if format != UNICODE || bytes.len() > MAX_TEXT + 2 || bytes.len() % 2 != 0 {
        return None;
    }
    let end = bytes.chunks_exact(2).position(|unit| unit == [0, 0])? * 2;
    let text = &bytes[..end];
    (bytes[end..].iter().all(|&b| b == 0) && valid_text(text)).then_some(text)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::RefCell;

    #[derive(Default)]
    struct Mock {
        state: u64,
        local: Vec<u8>,
        reads: usize,
        writes: Vec<(u32, Vec<u8>)>,
        revoke_on_query: bool,
    }

    thread_local! {
        static HOST: RefCell<Mock> = RefCell::new(Mock::default());
    }

    extern "C" fn sequence() -> u64 {
        HOST.with_borrow(|host| host.state)
    }

    extern "C" fn read(seq: u32, fmt: u32, dst: *mut u8, capacity: u32) -> i32 {
        HOST.with_borrow_mut(|host| {
            host.reads += 1;
            if seq != host.state as u32 || seq == 0 || host.state & format_bit(fmt).unwrap_or(0) == 0 {
                return -1;
            }
            if dst.is_null() && capacity == 0 {
                if host.revoke_on_query {
                    host.state = 0;
                }
            } else if !dst.is_null() && capacity as usize >= host.local.len() {
                // SAFETY: serve passes the capacity of the destination slice.
                unsafe { std::ptr::copy_nonoverlapping(host.local.as_ptr(), dst, host.local.len()) }
            } else {
                return -1;
            }
            host.local.len() as i32
        })
    }

    extern "C" fn write(seq: u32, fmt: u32, src: *const u8, len: u32) -> u32 {
        HOST.with_borrow_mut(|host| {
            if seq != host.state as u32 || seq == 0 {
                return 0;
            }
            // SAFETY: receive lends the slice until this call returns.
            let copy = unsafe { std::slice::from_raw_parts(src, len as usize) }.to_vec();
            host.writes.push((fmt, copy));
            host.state = u64::from(seq + 1) | format_bit(fmt).unwrap_or(0);
            seq + 1
        })
    }

    const TEXT: [u8; 6] = [13, 0, 0, 0, 0, 0];
    const IMAGE: [u8; 6] = [8, 0, 0, 0, 0, 0];
    const CAPABILITIES: [u8; 16] = [1, 0, 0, 0, 1, 0, 12, 0, 2, 0, 0, 0, 2, 0, 0, 0];

    fn pdu(kind: u16, flags: u16, data: &[u8]) -> Vec<u8> {
        message(kind, flags, data).encode_unframed_pdu().unwrap()
    }

    fn send(clip: &mut Clipboard, kind: u16, flags: u16, data: &[u8]) -> Vec<Vec<u8>> {
        clip.process(&pdu(kind, flags, data)).unwrap().iter()
            .map(|msg| msg.encode_unframed_pdu().unwrap()).collect()
    }

    fn setup(state: u64, local: Vec<u8>) -> Clipboard {
        HOST.set(Mock { state, local, ..Mock::default() });
        let mut clip = Clipboard::with_host(Callbacks { sequence, read, write });
        assert!(clip.poll().is_empty());
        assert!(send(&mut clip, DATA_REQUEST, 0, &UNICODE.to_le_bytes()).is_empty());
        assert!(send(&mut clip, CAPS, 0, &CAPABILITIES).is_empty());
        let initial = send(&mut clip, MONITOR_READY, 0, &[]);
        assert_eq!(initial.len(), 2);
        assert_eq!(initial[0], pdu(CAPS, 0, &CAPABILITIES));
        let mut formats = vec![];
        if state & HAS_DIB != 0 { formats.extend(IMAGE) }
        if state & HAS_TEXT != 0 { formats.extend(TEXT) }
        assert_eq!(initial[1], pdu(FORMAT_LIST, 0, &formats));
        assert!(send(&mut clip, LIST_RESPONSE, RESPONSE_OK, &[]).is_empty());
        clip
    }

    #[test]
    fn opt_in_is_required_and_single_use() {
        assert_eq!(sl_native_clipboard_v1(), 1);
        assert!(Clipboard::new().is_none());
        assert_eq!(sl_native_clipboard_init_v1(Some(sequence), None, Some(write)), 0);
        assert!(Clipboard::new().is_none());
        assert_eq!(sl_native_clipboard_init_v1(Some(sequence), Some(read), Some(write)), 1);
        assert!(Clipboard::new().is_some());
        assert!(Clipboard::new().is_none());
        assert_eq!(sl_native_clipboard_init_v1(Some(sequence), Some(read), Some(write)), 0);
    }

    #[test]
    fn unicode_both_directions_and_no_echo() {
        let text: Vec<u8> = "第一行\r\n第二行🦀".encode_utf16().flat_map(u16::to_le_bytes).collect();
        let mut clip = setup(HAS_TEXT | 1, text.clone());
        let mut terminated = text.clone();
        terminated.extend([0, 0]);
        assert_eq!(send(&mut clip, DATA_REQUEST, 0, &UNICODE.to_le_bytes()),
                   [pdu(DATA_RESPONSE, RESPONSE_OK, &terminated)]);
        assert_eq!(send(&mut clip, FORMAT_LIST, 0, &TEXT),
                   [pdu(LIST_RESPONSE, RESPONSE_OK, &[]), pdu(DATA_REQUEST, 0, &UNICODE.to_le_bytes())]);
        assert!(send(&mut clip, DATA_RESPONSE, RESPONSE_OK, &terminated).is_empty());
        assert!(clip.poll().is_empty());
        HOST.with_borrow(|host| assert_eq!(host.writes, [(UNICODE, text)]));
    }

    #[test]
    fn bitmap_precedence_and_multichunk_transfer() {
        use ironrdp_svc::StaticVirtualChannel;
        let mut bitmap = vec![0x42; 40 + 64 * 64 * 4];
        bitmap[..40].fill(0);
        bitmap[0] = 40;
        bitmap[4] = 64;
        bitmap[8] = 64;
        bitmap[12] = 1;
        bitmap[14] = 32;
        let mut clip = setup(HAS_DIB | HAS_TEXT | 41, bitmap.clone());
        let response = clip.process(&pdu(DATA_REQUEST, 0, &DIB.to_le_bytes())).unwrap();
        assert_eq!(response[0].encode_unframed_pdu().unwrap(), pdu(DATA_RESPONSE, RESPONSE_OK, &bitmap));
        let formats = [TEXT, IMAGE].concat();
        assert_eq!(send(&mut clip, FORMAT_LIST, 0, &formats)[1], pdu(DATA_REQUEST, 0, &DIB.to_le_bytes()));
        let chunks = StaticVirtualChannel::chunkify(response).unwrap();
        assert!(chunks.len() > 1);
        let mut channel = StaticVirtualChannel::new(clip);
        for chunk in chunks {
            assert!(channel.process(chunk.filled()).unwrap().is_empty());
        }
        HOST.with_borrow(|host| assert_eq!(host.writes, [(DIB, bitmap)]));
    }

    #[test]
    fn disabled_or_unadvertised_never_reads_or_writes() {
        let mut clip = setup(HAS_TEXT | 1, vec![65, 0]);
        let denied = pdu(DATA_RESPONSE, RESPONSE_FAIL, &[]);
        assert_eq!(send(&mut clip, DATA_REQUEST, 0, &DIB.to_le_bytes())[0], denied);
        HOST.with_borrow_mut(|host| host.state = 0);
        assert!(!clip.active());
        assert_eq!(send(&mut clip, DATA_REQUEST, 0, &UNICODE.to_le_bytes())[0], denied);
        assert_eq!(send(&mut clip, FORMAT_LIST, 0, &TEXT).len(), 1);
        send(&mut clip, DATA_RESPONSE, RESPONSE_OK, &[65, 0, 0, 0]);
        HOST.with_borrow(|host| {
            assert_eq!(host.reads, 0);
            assert!(host.writes.is_empty());
        });
        HOST.with_borrow_mut(|host| host.state = HAS_TEXT | 2);
        assert_eq!(clip.poll().len(), 1);
        send(&mut clip, LIST_RESPONSE, RESPONSE_OK, &[]);
        HOST.with_borrow_mut(|host| host.revoke_on_query = true);
        assert_eq!(send(&mut clip, DATA_REQUEST, 0, &UNICODE.to_le_bytes())[0], denied);
        HOST.with_borrow(|host| assert_eq!(host.reads, 1));
    }

    #[test]
    fn old_responses_cannot_overwrite_a_newer_copy() {
        let mut clip = setup(3, vec![]);
        assert_eq!(send(&mut clip, FORMAT_LIST, 0, &IMAGE).len(), 2);
        assert_eq!(send(&mut clip, FORMAT_LIST, 0, &TEXT).len(), 1);
        assert_eq!(send(&mut clip, DATA_RESPONSE, RESPONSE_OK, &[0; 40]),
                   [pdu(DATA_REQUEST, 0, &UNICODE.to_le_bytes())]);
        HOST.with_borrow_mut(|host| host.state = HAS_TEXT | 4);
        send(&mut clip, DATA_RESPONSE, RESPONSE_OK, &[65, 0, 0, 0]);
        assert_eq!(clip.poll().len(), 1);
        send(&mut clip, LIST_RESPONSE, RESPONSE_OK, &[]);
        send(&mut clip, FORMAT_LIST, 0, &TEXT);
        HOST.with_borrow_mut(|host| host.state = 0);
        assert!(clip.poll().is_empty());
        HOST.with_borrow_mut(|host| host.state = HAS_TEXT | 4);
        send(&mut clip, DATA_RESPONSE, RESPONSE_OK, &[65, 0, 0, 0]);
        HOST.with_borrow(|host| assert!(host.writes.is_empty()));
    }

    #[test]
    fn short_names_and_invalid_lengths() {
        let mut short = [0; 36];
        short[..4].copy_from_slice(&DIB.to_le_bytes());
        assert_eq!(advertised_format(&short, false, ASCII_NAMES), Some(Some(DIB)));
        assert!(advertised_format(&short[..35], false, 0).is_none());
        assert!(advertised_format(&TEXT[..5], true, 0).is_none());
        assert!(advertised_format(&TEXT, true, ASCII_NAMES).is_none());
        assert!(server_long_names(&CAPABILITIES[..15]).is_none());
        assert!(valid_size(UNICODE, MAX_TEXT));
        assert!(valid_size(DIB, MAX_DIB));
        assert!(!valid_size(UNICODE, MAX_TEXT + 2));
        assert!(!valid_size(DIB, MAX_DIB + 1));
        assert!(decode_data(DIB, &[0; 39]).is_none());
        assert!(decode_data(UNICODE, &[65, 0]).is_none());
        assert!(decode_data(UNICODE, &[65, 0, 0]).is_none());
        assert!(decode_data(UNICODE, &[0, 216, 0, 0]).is_none());
        assert!(decode_data(UNICODE, &[0, 0, 65, 0, 0, 0]).is_none());
        let mut clip = setup(HAS_TEXT | 1, vec![]);
        let mut invalid = pdu(DATA_REQUEST, 0, &UNICODE.to_le_bytes());
        invalid[4..8].copy_from_slice(&u32::MAX.to_le_bytes());
        assert!(clip.process(&invalid[..7]).unwrap().is_empty());
        let response = clip.process(&invalid).unwrap();
        assert_eq!(response[0].encode_unframed_pdu().unwrap(), pdu(DATA_RESPONSE, RESPONSE_FAIL, &[]));
        HOST.with_borrow(|host| assert_eq!(host.reads, 0));
    }
}
