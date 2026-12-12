// Included by windows_abi.rs in each transport. Only the socket owner calls
// this, once on an explicit Stop, immediately before releasing the handle.
use super::{SessionState, catch_unwind, AssertUnwindSafe, c_void};
use ironrdp_pdu::{mcs::{DisconnectProviderUltimatum, DisconnectReason}, x224::X224};
use ironrdp_tokio::FramedWrite;
use std::time::Duration;

const SENT: u32 = 0;
const WRITE_FAILED: u32 = 1;
const DEADLINE: u32 = 2;
const INVALID: u32 = 3;

async fn notify(stream: &mut impl FramedWrite, budget: Duration) -> u32 {
    let request = X224(DisconnectProviderUltimatum::from_reason(DisconnectReason::UserRequested));
    let Ok(bytes) = ironrdp_core::encode_vec(&request) else { return INVALID };
    // The IronRDP Tokio writer flushes the existing TLS stream before returning.
    // MS-RDPBCGR 1.3.1.4.1 calls for closing immediately after this PDU.
    match tokio::time::timeout(budget, stream.write_all(&bytes)).await {
        Ok(Ok(())) => SENT,
        Ok(Err(_)) => WRITE_FAILED,
        Err(_) => DEADLINE,
    }
}

/// # Safety
/// An exclusively borrowed live session. The sole permitted next call is release.
#[unsafe(no_mangle)]
pub unsafe extern "system" fn sl_native_session_disconnect_v1(p: *mut c_void) -> u32 {
    if p.is_null() { return INVALID; }
    let state = unsafe { &mut *p.cast::<SessionState>() };
    catch_unwind(AssertUnwindSafe(|| {
        let session = &mut state._connected;
        state._runtime.block_on(async {
            session.release_manual_input_on_close().await;
            // The legacy release path must not send any input after the ultimatum.
            session.deferred_manual_eligible = false;
            notify(&mut session.framed, Duration::from_millis(200)).await
        })
    })).unwrap_or(INVALID)
}

#[cfg(test)]
mod tests {
    use super::*;
    use ironrdp_tokio::TokioFramed;
    use tokio::io::{duplex, AsyncReadExt};

    #[test]
    fn user_stop_writes_exactly_one_disconnect_and_never_waits_for_ack() {
        tokio::runtime::Builder::new_current_thread().enable_time().build().unwrap().block_on(async {
            let (tx, mut rx) = duplex(64);
            let mut stream = TokioFramed::new(tx);
            assert_eq!(notify(&mut stream, Duration::from_millis(200)).await, SENT);
            drop(stream);
            let mut wire = Vec::new();
            rx.read_to_end(&mut wire).await.unwrap();
            assert_eq!(wire, [3, 0, 0, 9, 2, 0xf0, 0x80, 0x21, 0x80]);
        });
    }

    #[test]
    fn blocked_or_broken_transport_cannot_hold_shutdown() {
        tokio::runtime::Builder::new_current_thread().enable_time().build().unwrap().block_on(async {
            let (tx, rx) = duplex(1);
            let mut stream = TokioFramed::new(tx);
            assert_eq!(notify(&mut stream, Duration::from_millis(5)).await, DEADLINE);
            drop(rx);
            assert_eq!(notify(&mut stream, Duration::from_millis(200)).await, WRITE_FAILED);
        });
    }
}
