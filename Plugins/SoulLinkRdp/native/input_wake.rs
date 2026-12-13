//! A signal may only interrupt a pending receive. It carries no session pointer,
//! command or credentials. The owner still serializes all writes and teardown.
use std::collections::HashMap;
use std::future::{Future, poll_fn};
use std::pin::pin;
use std::sync::{Arc, Mutex, OnceLock};
use std::sync::atomic::{AtomicU64, Ordering};
use std::task::Poll;
use tokio::sync::Notify;

static NEXT: AtomicU64 = AtomicU64::new(1);
static ACTIVE: OnceLock<Mutex<HashMap<u64, Arc<Notify>>>> = OnceLock::new();

fn active() -> &'static Mutex<HashMap<u64, Arc<Notify>>> {
    ACTIVE.get_or_init(|| Mutex::new(HashMap::new()))
}

pub(crate) struct Registration {
    id: u64,
    notice: Arc<Notify>,
}

impl Registration {
    pub(crate) fn bind(slot: &mut Option<Self>) -> u64 {
        if slot.is_some() { return 0; }
        let Ok(mut items) = active().lock() else { return 0 };
        let Ok(id) = NEXT.fetch_update(Ordering::Relaxed, Ordering::Relaxed, |id| id.checked_add(1))
            else { return 0 };
        let notice = Arc::new(Notify::new());
        items.insert(id, notice.clone());
        *slot = Some(Self { id, notice });
        id
    }
}

impl Drop for Registration {
    fn drop(&mut self) {
        if let Ok(mut items) = active().lock() { items.remove(&self.id); }
    }
}

// A late notification can only reach its old Arc, never a subsequent session.
#[unsafe(no_mangle)]
pub extern "system" fn sl_native_input_wake_signal_v1(id: u64) {
    let notice = active().lock().ok().and_then(|items| items.get(&id).cloned());
    if let Some(notice) = notice { notice.notify_one(); }
}

pub(crate) async fn read_or_wake<F: Future>(read: F, wake: Option<&Registration>) -> Option<F::Output> {
    let Some(wake) = wake else { return Some(read.await) };
    let mut signal = pin!(wake.notice.notified());
    let mut read = pin!(read);
    poll_fn(|cx| {
        if signal.as_mut().poll(cx).is_ready() { Poll::Ready(None) }
        else { read.as_mut().poll(cx).map(Some) }
    }).await
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::future::{pending, ready};
    use std::time::Duration;

    #[test]
    fn coalesced_signals_are_scoped_to_one_owner_and_retired_on_drop() {
        let mut a = None;
        let mut b = None;
        let id = Registration::bind(&mut a);
        assert_ne!(id, 0);
        assert_eq!(Registration::bind(&mut a), 0);
        assert_ne!(id, Registration::bind(&mut b));
        sl_native_input_wake_signal_v1(id);
        sl_native_input_wake_signal_v1(id);
        tokio::runtime::Builder::new_current_thread().enable_time().build().unwrap().block_on(async {
            assert_eq!(read_or_wake(ready(7), b.as_ref()).await, Some(7));
            assert_eq!(read_or_wake(ready(7), a.as_ref()).await, None);
            assert_eq!(read_or_wake(ready(7), a.as_ref()).await, Some(7));
            drop(a);
            sl_native_input_wake_signal_v1(id);
            assert!(!active().lock().unwrap().contains_key(&id));
            assert_eq!(read_or_wake(ready(7), b.as_ref()).await, Some(7));
            assert_eq!(read_or_wake(ready(7), None).await, Some(7));
        });
    }

    #[test]
    fn pending_read_is_woken_from_another_thread() {
        let mut wake = None;
        let id = Registration::bind(&mut wake);
        tokio::runtime::Builder::new_current_thread().enable_time().build().unwrap().block_on(async {
            let thread = std::thread::spawn(move || {
                std::thread::sleep(Duration::from_millis(5));
                sl_native_input_wake_signal_v1(id);
            });
            let start = std::time::Instant::now();
            assert!(tokio::time::timeout(Duration::from_millis(250),
                read_or_wake(pending::<()>(), wake.as_ref())).await.unwrap().is_none());
            println!("input wake including 5 ms producer delay: {:?}", start.elapsed());
            thread.join().unwrap();
        });
    }

    #[test]
    fn partial_packet_survives_an_input_wake() {
        use tokio::io::AsyncWriteExt;
        let mut wake = None;
        let id = Registration::bind(&mut wake);
        tokio::runtime::Builder::new_current_thread().enable_time().build().unwrap().block_on(async {
            let (socket, mut peer) = tokio::io::duplex(16);
            let mut framed = ironrdp_tokio::TokioFramed::new(socket);
            let bytes = [3, 0, 0, 7, 2, 0xf0, 0x80];
            peer.write_all(&bytes[..5]).await.unwrap();
            tokio::spawn(async move {
                tokio::time::sleep(Duration::from_millis(5)).await;
                sl_native_input_wake_signal_v1(id);
            });
            assert!(tokio::time::timeout(Duration::from_millis(250),
                read_or_wake(framed.read_pdu(), wake.as_ref())).await.unwrap().is_none());
            assert_eq!(framed.peek(), &bytes[..5]);
            peer.write_all(&bytes[5..]).await.unwrap();
            let (_, packet) = framed.read_pdu().await.unwrap();
            assert_eq!(&packet[..], &bytes);
        });
    }
}
