//! The bitmap and GFX readers share this single owner of the negotiated SVC.
//! All writes use their existing TLS stream, outside cancellable read futures.
use std::{borrow::Cow, collections::VecDeque, time::Duration};
use ironrdp_connector::ConnectionResult;
use ironrdp_core::{WriteBuf, encode_buf};
use ironrdp_pdu::{mcs, rdp::vc::ChannelControlFlags as Flags, x224::X224};
use ironrdp_svc::{StaticVirtualChannel, SvcMessage};
use ironrdp_tokio::{Framed, FramedWrite};
use crate::clipboard::Clipboard;

const MAX_PDU: usize = 16 * 1024 * 1024 + 12; // CF_DIB, header and legacy padding
const BATCH: usize = 256 * 1024;
const CHUNK: usize = 1600;

struct Pending {
    body: Vec<u8>,
    sent: usize,
    sensitive: bool,
}

impl Pending {
    fn cancel(&mut self) {
        // A started static-channel message cannot be interrupted by another
        // message. Finish the declared length without forwarding more data.
        if self.sent == 0 {
            self.body = vec![5, 0, 2, 0, 0, 0, 0, 0];
        } else {
            self.body[self.sent..].fill(0);
        }
        self.sensitive = false;
    }

    fn encode(&mut self, id: u16, user: u16, output: &mut WriteBuf) -> Option<()> {
        while self.sent < self.body.len() && output.filled_len() < BATCH {
            let end = (self.sent + CHUNK).min(self.body.len());
            let mut flags = Flags::FLAG_SHOW_PROTOCOL;
            if self.sent == 0 { flags |= Flags::FLAG_FIRST; }
            if end == self.body.len() { flags |= Flags::FLAG_LAST; }
            let mut bytes = [0u8; 8 + CHUNK];
            bytes[..4].copy_from_slice(&(self.body.len() as u32).to_le_bytes());
            bytes[4..8].copy_from_slice(&flags.bits().to_le_bytes());
            let len = end - self.sent;
            bytes[8..8 + len].copy_from_slice(&self.body[self.sent..end]);
            encode_buf(&X224(mcs::SendDataRequest {
                initiator_id: user,
                channel_id: id,
                user_data: Cow::Borrowed(&bytes[..8 + len]),
            }), output).ok()?;
            self.sent = end;
        }
        Some(())
    }
}

#[derive(Default)]
pub(crate) struct Wire {
    id: Option<u16>,
    user: u16,
    channel: Option<StaticVirtualChannel>,
    outbound: VecDeque<Pending>,
    skipping: Option<(usize, u16)>,
}

impl Wire {
    pub(crate) fn take(result: &mut ConnectionResult) -> Self {
        let id = result.static_channels.get_channel_id_by_type::<Clipboard>();
        let channel = result.static_channels.remove_by_type::<Clipboard>();
        if channel.is_none() || id.is_none_or(|n| n == 0 || n == result.io_channel_id
            || n == result.user_channel_id || Some(n) == result.message_channel_id
            || result.static_channels.get_by_channel_id(n).is_some()) {
            return Self::default();
        }
        Self { id, user: result.user_channel_id, channel, ..Self::default() }
    }

    fn enqueue(&mut self, messages: Vec<SvcMessage>) -> Option<()> {
        for message in messages {
            let body = message.encode_unframed_pdu().ok()?;
            if !(8..=MAX_PDU).contains(&body.len()) || self.outbound.len() >= 32 { return None; }
            let sensitive = body.starts_with(&[5, 0, 1, 0]);
            if sensitive && self.outbound.iter().any(|p| p.sensitive) { return None; }
            self.outbound.push_back(Pending { body, sent: 0, sensitive });
        }
        Some(())
    }

    fn receive(&mut self, data: &[u8]) -> Option<()> {
        let size = u32::from_le_bytes(data.get(..4)?.try_into().ok()?) as usize;
        let flags = Flags::from_bits_retain(u32::from_le_bytes(data.get(4..8)?.try_into().ok()?));
        // Bound memory before IronRDP reassembles the fragments. CLIPRDR
        // never requests VC compression, so compressed fragments are invalid.
        if flags.contains(Flags::PACKET_COMPRESSED) { return None; }
        if size > MAX_PDU {
            if flags.contains(Flags::FLAG_FIRST) {
                let kind = u16::from_le_bytes(data.get(8..10)?.try_into().ok()?);
                self.skipping = Some((size, kind));
            }
            let (expected, kind) = self.skipping?;
            if size != expected { return None; }
            if !flags.contains(Flags::FLAG_LAST) { return Some(()); }
            self.skipping = None;
            // Clear the outstanding request on a rejected, oversized reply.
            // Feed the protocol processor a failure, not any untrusted bytes.
            if kind == 5 {
                return self.receive(&[8,0,0,0,3,0,0,0,5,0,2,0,0,0,0,0]);
            }
            return Some(());
        }
        if self.skipping.is_some() { return None; }
        let replies = self.channel.as_mut()?.process(data).ok()?;
        self.enqueue(replies)
    }

    pub(crate) fn route(&mut self, packet: &[u8]) -> bool {
        let Some(id) = self.id else { return false };
        let Ok(ctx) = mcs::decode_send_data_indication(packet) else { return false };
        if ctx.channel_id != id { return false; }
        if self.channel.is_some() && self.receive(ctx.user_data).is_none() {
            // A broken optional channel must not end a healthy graphics session.
            self.channel = None;
            self.outbound.retain(|p| p.sent != 0);
        }
        true
    }

    pub(crate) fn pending(&self) -> bool { !self.outbound.is_empty() }

    // Never split a TPKT across polls. A cancelled partial TLS write is fatal:
    // the owner must not put any further bytes on an interrupted stream.
    pub(crate) async fn pump<S: FramedWrite>(&mut self, framed: &mut Framed<S>) -> bool {
        let Some(id) = self.id else { return true };
        if let Some(clip) = self.channel.as_mut()
            .and_then(|svc| svc.channel_processor_downcast_mut::<Clipboard>()) {
            let announcements = clip.poll();
            if self.enqueue(announcements).is_none() { self.channel = None; }
        }
        if !self.pending() { return true; }
        let mut output = WriteBuf::new();
        while let Some(p) = self.outbound.front_mut() {
            if p.sensitive && !self.channel.as_ref()
                .and_then(|svc| svc.channel_processor_downcast_ref::<Clipboard>())
                .is_some_and(Clipboard::active) {
                p.cancel();
            }
            if p.encode(id, self.user, &mut output).is_none() { return false; }
            if p.sent < p.body.len() { break; }
            self.outbound.pop_front();
            if output.filled_len() >= BATCH { break; }
        }
        matches!(tokio::time::timeout(Duration::from_millis(1200),
            framed.write_all(output.filled())).await, Ok(Ok(())))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use ironrdp_pdu::{gcc::ChannelName, PduResult};
    use ironrdp_svc::{SvcProcessor, server_encode_svc_messages};

    #[derive(Debug)]
    struct Echo;
    ironrdp_core::impl_as_any!(Echo);
    impl SvcProcessor for Echo {
        fn channel_name(&self) -> ChannelName {ChannelName::from_static(b"cliprdr\0")}
        fn process(&mut self, bytes:&[u8]) -> PduResult<Vec<SvcMessage>> {
            Ok(vec![SvcMessage::from(bytes.to_vec())])
        }
    }

    fn wire() -> Wire {
        Wire { id:Some(1006), user:1002, channel:Some(StaticVirtualChannel::new(Echo)), ..Wire::default() }
    }

    fn server_packets(wire:&mut Wire, body:Vec<u8>) {
        let bytes=server_encode_svc_messages(vec![SvcMessage::from(body)],1006,1002).unwrap();
        let mut rest=&bytes[..];
        while !rest.is_empty() {
            let end=u16::from_be_bytes([rest[2],rest[3]]) as usize;
            assert!(wire.route(&rest[..end]));
            rest=&rest[end..];
        }
    }

    #[test]
    fn disabled_and_unrelated_channels_are_not_claimed() {
        let bytes=server_encode_svc_messages(vec![SvcMessage::from(vec![0u8;8])],1005,1002).unwrap();
        assert!(!Wire::default().route(&bytes));
        assert!(!wire().route(&bytes));
        assert!(!wire().route(&[]));
    }

    #[test]
    fn maximum_image_reassembles_and_uses_complete_tpkt_batches() {
        let mut channel=wire();
        let mut image=vec![0xB5;16*1024*1024+8];
        image[..8].copy_from_slice(&[5,0,1,0,0,0,0,1]);
        server_packets(&mut channel,image.clone());
        let mut message=channel.outbound.pop_front().unwrap();
        assert!(message.sensitive);
        assert_eq!(message.body,image);
        let mut received=0;
        let mut batches=0;
        while message.sent < message.body.len() {
            let mut output=WriteBuf::new();
            message.encode(1006,1002,&mut output).unwrap();
            let mut rest=output.filled();
            assert!(!rest.is_empty() && rest.len()<BATCH+CHUNK+64);
            batches+=1;
            while !rest.is_empty() {
                let end=u16::from_be_bytes([rest[2],rest[3]]) as usize;
                let X224(request)=ironrdp_core::decode::<X224<mcs::SendDataRequest<'_>>>(&rest[..end]).unwrap();
                assert_eq!((request.channel_id,request.initiator_id),(1006,1002));
                let data=request.user_data;
                assert_eq!(u32::from_le_bytes(data[..4].try_into().unwrap()) as usize,image.len());
                let flags=Flags::from_bits_retain(u32::from_le_bytes(data[4..8].try_into().unwrap()));
                assert_eq!(flags.contains(Flags::FLAG_FIRST), received==0);
                let next=received+data.len()-8;
                assert_eq!(&image[received..next], &data[8..]);
                assert_eq!(flags.contains(Flags::FLAG_LAST), next==image.len());
                received=next;
                rest=&rest[end..];
            }
        }
        assert_eq!(received,image.len());
        assert!(batches>1);
    }

    #[test]
    fn revocation_before_or_during_delivery_stops_sensitive_data() {
        let mut msg=Pending{body:vec![42;BATCH*2],sent:0,sensitive:true};
        msg.encode(1006,1002,&mut WriteBuf::new()).unwrap();
        let n=msg.sent;
        assert!(n>0 && n<msg.body.len());
        msg.cancel();
        assert!(msg.body[n..].iter().all(|&b| b==0));
        assert_eq!(msg.body.len(),BATCH*2);
        let mut msg=Pending{body:vec![42;1600],sent:0,sensitive:true};
        msg.cancel();
        assert_eq!(msg.body,[5,0,2,0,0,0,0,0]);
    }

    #[test]
    fn oversized_image_signals_failure_without_stalling_next_transfer() {
        let mut channel=wire();
        let mut first=vec![0u8;16];
        first[..4].copy_from_slice(&((MAX_PDU+1) as u32).to_le_bytes());
        first[4]=1;
        first[8]=5;
        channel.receive(&first).unwrap();
        assert!(!channel.pending());
        first[4]=2;
        channel.receive(&first).unwrap();
        assert_eq!(channel.outbound.pop_front().unwrap().body,[5,0,2,0,0,0,0,0]);
        let next=vec![1,0,0,0,0,0,0,0];
        server_packets(&mut channel,next.clone());
        assert_eq!(channel.outbound.pop_front().unwrap().body,next);
    }
}
