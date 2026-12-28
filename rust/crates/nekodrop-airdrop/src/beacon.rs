// SPDX-License-Identifier: GPL-2.0-only
//! The Bluetooth advertisement that makes Apple devices nearby turn AWDL on
//! and announce AirDrop. Sent in-process through WinRT (the old engine started
//! Windows PowerShell and compiled C# for it on every start).
//!
//! One publisher serves the whole process. Users take a handle with a role:
//! "looking" (the send window is open) or "standby" (receiving). `repulse`
//! makes a clean 2.5 s silent gap and a fresh rising edge, which wakes iOS
//! sharingd; `hold` pauses advertising during bulk transfers, since on combo
//! cards Bluetooth takes airtime from Wi-Fi.
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::mpsc::{channel, Receiver, RecvTimeoutError, Sender};
use std::sync::{Arc, LazyLock, Mutex};
use std::time::{Duration, Instant};

/// Windows rotates a continuous publisher's random BLE address after 15 minutes
/// without changing the payload; rotate proactively just beforehand with a fresh
/// slot-3 nonce so the retiring address cannot empty Apple's `bleHashes` set.
const PRE_NRPA_ROTATE: Duration = Duration::from_secs(14 * 60);
const MT7921_ONLY: bool = option_env!("NEKODROP_MT7921_ONLY").is_some();
const START_WAIT: Duration = Duration::from_secs(5);
const START_TRIES: u32 = 3;
const GAP: Duration = Duration::from_millis(2500);
const TICK: Duration = Duration::from_millis(500);

#[derive(Clone, Copy)]
enum Cmd {
    Pulse(u64),
    Hold(bool),
    Mode(bool),
    Extended(bool),
    Stop,
}

#[derive(Default)]
struct Shared {
    signal: Signal,
    tx: Option<Sender<Cmd>>,
    refs: u32,
    looking_refs: u32,
    on: bool,
    said: String,
    thread: Option<std::thread::JoinHandle<()>>,
}

static BEACON_EPOCH: AtomicU64 = AtomicU64::new(0);

/// A live publisher lease can be in the Windows queue without broadcasting.
/// Each worker owns its signal so a late stop cannot reset a newer search.
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Phase {
    #[default]
    Unavailable,
    Waiting,
    Advertising,
    Paused,
}

#[derive(Default, Clone, Copy)]
struct Publication {
    phase: Phase,
    epoch: u64,
    contended: bool,
    extended: bool,
}

#[derive(Clone, Default)]
struct Signal(Arc<Mutex<Publication>>);

impl Signal {
    fn get(&self) -> Publication {
        *self.0.lock().unwrap_or_else(|e| e.into_inner())
    }

    fn set_extended(&self, value: bool) {
        self.0.lock().unwrap_or_else(|e| e.into_inner()).extended = value;
    }

    fn update(&self, phase: Phase) {
        let mut state = self.0.lock().unwrap_or_else(|e| e.into_inner());
        if state.phase == phase {
            return;
        }
        if state.phase == Phase::Advertising {
            clear_started_at(state.epoch);
        }
        if phase == Phase::Advertising {
            state.epoch = BEACON_EPOCH.fetch_add(1, Ordering::AcqRel) + 1;
            set_started_at(state.epoch, Instant::now());
            if state.phase == Phase::Waiting {
                log::info!("Bluetooth beacon on after waiting for an advertising slot");
            }
        }
        if phase == Phase::Waiting {
            state.contended = true;
        }
        state.phase = phase;
    }
}

/// Windows keeps an advertisement in `Waiting` while the adapter has no room for
/// another one. A policy or radio failure ends in `Aborted` instead.
pub fn waits_for_room(said: &str) -> bool {
    said.contains("AdvertisementPublisherStatus(1)")
}
// The publisher can start while acquire holds SHARED. Never nest these locks.
static BEACON_STARTED_AT: Mutex<Option<(u64, Instant)>> = Mutex::new(None);

fn clear_epoch_start(slot: &mut Option<(u64, Instant)>, epoch: u64) {
    if slot.is_some_and(|(e, _)| e == epoch) {
        *slot = None;
    }
}

fn set_started_at(epoch: u64, at: Instant) {
    *BEACON_STARTED_AT.lock().unwrap_or_else(|e| e.into_inner()) = Some((epoch, at));
}

fn clear_started_at(epoch: u64) {
    clear_epoch_start(&mut BEACON_STARTED_AT.lock().unwrap_or_else(|e| e.into_inner()), epoch);
}

static SHARED: LazyLock<Mutex<Shared>> = LazyLock::new(|| Mutex::new(Shared::default()));

/// A handle on the process-wide beacon.
pub struct Beacon {
    looking: bool,
    /// The worker accepted this lease. Use phase() to check the actual broadcast.
    pub on: bool,
    pub said: String,
    released: bool,
    signal: Signal,
}

impl Beacon {
    #[cfg(test)]
    pub(crate) fn offline() -> Self {
        Self { looking: false, on: false, said: String::new(), released: true, signal: Signal::default() }
    }

    pub fn acquire(looking: bool) -> Beacon {
        let mut need_edge = false;
        let (on, said, signal) = {
            let mut s = SHARED.lock().unwrap_or_else(|e| e.into_inner());
            if s.on && s.tx.is_some() {
                s.refs += 1;
                if looking {
                    s.looking_refs += 1;
                    if let Some(tx) = &s.tx {
                        let _ = tx.send(Cmd::Mode(true));
                    }
                    // One rising edge per standby -> foreground transition.
                    need_edge = s.looking_refs == 1;
                }
            } else {
                let (ready_tx, ready_rx) = channel::<String>();
                let (tx, rx) = channel::<Cmd>();
                let standby = std::env::var("NEKODROP_BEACON_STANDBY_S").ok().and_then(|v| v.parse::<u64>().ok()).unwrap_or(0);
                let hashes = crate::identity::apple().map(|a| a.ble_hashes());
                s.signal = Signal::default();
                let signal = s.signal.clone();
                let thread = std::thread::Builder::new()
                    .name("beacon".into())
                    .spawn(move || run(rx, ready_tx, looking, standby, signal, |recent| start(&hashes, recent)))
                    .ok();
                let said = ready_rx.recv_timeout(START_WAIT * (START_TRIES + 1)).unwrap_or_else(|_| "no answer".into());
                s.on = said == "leased";
                s.said = if s.on { String::new() } else { said };
                if s.on {
                    s.tx = Some(tx);
                    s.refs = 1;
                    s.looking_refs = looking as u32;
                    s.thread = thread;
                    if s.signal.get().phase == Phase::Waiting {
                        log::info!("Bluetooth beacon waiting for a free advertising slot");
                    } else if s.signal.get().phase == Phase::Advertising {
                        log::info!("Bluetooth beacon on");
                    }
                } else {
                    log::warn!("no Bluetooth beacon ({}): a receiver shows up only while its own share sheet is open", s.said);
                }
            }
            (s.on, s.said.clone(), s.signal.clone())
        };
        let b = Beacon { looking, on, said, released: !on, signal };
        if need_edge && b.repulse() {
            log::info!("Bluetooth beacon re-pulsed (looking_start)");
        }
        b
    }

    pub(crate) fn phase(&self) -> Phase {
        if self.on { self.signal.get().phase } else { Phase::Unavailable }
    }

    pub fn queued(&self) -> bool {
        self.on && self.phase() == Phase::Waiting
    }

    pub(crate) fn extended(&self) -> bool {
        self.signal.get().extended
    }

    pub(crate) fn request_extended(&self, enable: bool) {
        if MT7921_ONLY && self.on {
            send(Cmd::Extended(enable));
        }
    }

    pub fn epoch(&self) -> u64 {
        self.signal.get().epoch
    }

    /// Once Windows has made us queue, keep a successful slot during empty
    /// searches. A restart may take the entire rest of the on-demand session.
    pub(crate) fn preserve_slot(&self) -> bool {
        MT7921_ONLY && self.signal.get().contended
    }

    pub fn needs_pre_nrpa_rotation(&self, now: Instant) -> bool {
        let started = BEACON_STARTED_AT
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .map(|(_, t)| t);
        self.on && should_rotate_before_nrpa(started, now)
    }

    pub fn repulse(&self) -> bool {
        self.phase() == Phase::Advertising && send(Cmd::Pulse(self.epoch()))
    }

    pub fn hold(&self, on: bool) -> bool {
        send(Cmd::Hold(on))
    }
}

fn send(c: Cmd) -> bool {
    let s = SHARED.lock().unwrap_or_else(|e| e.into_inner());
    match &s.tx {
        Some(tx) if s.on => tx.send(c).is_ok(),
        _ => false,
    }
}

impl Drop for Beacon {
    fn drop(&mut self) {
        if self.released {
            return;
        }
        let mut join = None;
        {
            let mut s = SHARED.lock().unwrap_or_else(|e| e.into_inner());
            if self.looking && s.looking_refs > 0 {
                s.looking_refs -= 1;
            }
            s.refs = s.refs.saturating_sub(1);
            if s.refs == 0 {
                if let Some(tx) = s.tx.take() {
                    let _ = tx.send(Cmd::Stop);
                }
                s.on = false;
                join = s.thread.take();
            } else if s.looking_refs == 0 {
                if let Some(tx) = &s.tx {
                    let _ = tx.send(Cmd::Mode(false));
                }
            }
        }
        if let Some(j) = join {
            let _ = j.join();
        }
    }
}

#[cfg(any(windows, test))]
const MAX_RECENT_NONCES: usize = 4;

#[cfg(any(windows, test))]
fn record_recent_nonce(recent: &mut Vec<[u8; 2]>, nonce: [u8; 2]) {
    recent.push(nonce);
    if recent.len() > MAX_RECENT_NONCES {
        recent.remove(0);
    }
}

#[cfg(any(windows, test))]
fn pick_epoch_nonce(
    reserved: &[[u8; 2]],
    recent: &[[u8; 2]],
    mut next: impl FnMut() -> [u8; 2],
) -> [u8; 2] {
    loop {
        let nonce = next();
        if nonce != [0, 0] && !reserved.contains(&nonce) && !recent.contains(&nonce) {
            return nonce;
        }
    }
}

/// Type 5 (AirDrop): eight zeros, version 1, four two-byte slots and a zero.
#[cfg(any(windows, test))]
fn payload_with_nonce(hashes: &Option<String>, recent: &[[u8; 2]]) -> (Vec<u8>, Option<[u8; 2]>) {
    let mut h = [0u8; 8];
    let next_nonce = match hashes.as_deref().and_then(|x| hex::decode(x).ok()).filter(|v| v.len() == 8) {
        Some(v) => {
            h.copy_from_slice(&v);
            // adH3 duplicates adH1. Give each address its own entry in sharingd's set.
            let reserved = [[h[0], h[1]], [h[2], h[3]], [h[6], h[7]]];
            let next = || rand::Rng::gen(&mut rand::thread_rng());
            let nonce = pick_epoch_nonce(&reserved, recent, next);
            h[4..6].copy_from_slice(&nonce);
            Some(nonce)
        }
        None => {
            rand::Rng::fill(&mut rand::thread_rng(), &mut h);
            None
        }
    };
    let mut p = vec![0x05, 0x12];
    p.extend_from_slice(&[0; 8]);
    p.push(0x01);
    p.extend_from_slice(&h);
    p.push(0x00);
    (p, next_nonce)
}

trait Publisher {
    fn phase(&self) -> Phase;
    fn stop(&self);
    fn try_extended(&self) -> bool { false }
}

#[cfg(windows)]
mod win {
    use super::*;
    use windows::Devices::Bluetooth::Advertisement::{
        BluetoothLEAdvertisementPublisher, BluetoothLEAdvertisementPublisherStatus, BluetoothLEAdvertisementPublisherStatusChangedEventArgs,
        BluetoothLEManufacturerData,
    };
    use windows::Foundation::TypedEventHandler;
    use windows::Storage::Streams::DataWriter;

    const APPLE_COMPANY_ID: u16 = 0x004C;

    struct Win {
        p: BluetoothLEAdvertisementPublisher,
    }

    // Check the actual controller. OS version alone does not tell us whether
    // the driver exposes extended advertising. Limit the wait on the worker.
    fn supports_extended() -> bool {
        use windows::Devices::Bluetooth::BluetoothAdapter;
        use windows::Foundation::AsyncStatus;
        let Ok(op) = BluetoothAdapter::GetDefaultAsync() else { return false };
        let until = Instant::now() + TICK;
        while op.Status().ok() == Some(AsyncStatus::Started) {
            if Instant::now() >= until {
                let _ = op.Cancel();
                return false;
            }
            std::thread::sleep(Duration::from_millis(20));
        }
        if op.Status().ok() != Some(AsyncStatus::Completed) { return false; }
        let Ok(adapter) = op.GetResults() else { return false };
        adapter.IsLowEnergySupported().ok() == Some(true)
            && adapter.IsExtendedAdvertisingSupported().ok() == Some(true)
    }

    impl Publisher for Win {
        fn phase(&self) -> Phase {
            match self.p.Status() {
                Ok(BluetoothLEAdvertisementPublisherStatus::Started) => Phase::Advertising,
                Ok(BluetoothLEAdvertisementPublisherStatus::Waiting) if MT7921_ONLY => Phase::Waiting,
                _ => Phase::Unavailable,
            }
        }
        fn stop(&self) {
            let _ = self.p.Stop();
        }
        fn try_extended(&self) -> bool {
            if !MT7921_ONLY || !supports_extended() {
                log::info!("AirDrop: extended BLE unavailable or unconfirmed, keeping standard request");
                return false;
            }
            // Recheck after the asynchronous lookup. Never relinquish a slot
            // Windows just granted, or start a competing second publisher.
            if self.phase() != Phase::Waiting || self.p.Stop().is_err() {
                return false;
            }
            let until = Instant::now() + TICK;
            while self.p.Status().ok() != Some(BluetoothLEAdvertisementPublisherStatus::Stopped) {
                if Instant::now() >= until { return false; }
                std::thread::sleep(Duration::from_millis(20));
            }
            // Reuse the stopped publisher with the identical AirDrop payload.
            // Any failure leaves a stopped publisher for normal legacy recovery.
            self.p.SetUseExtendedAdvertisement(true).is_ok()
                && self.p.UseExtendedAdvertisement().ok() == Some(true)
                && self.p.Start().is_ok()
        }
    }

    pub fn start(
        hashes: &Option<String>,
        recent_nonces: &mut Vec<[u8; 2]>,
    ) -> Result<Box<dyn Publisher>, String> {
        let err = Arc::new(Mutex::new(String::new()));
        let mut last = String::from("Failed");
        for attempt in 1..=START_TRIES {
            let (bytes, next_nonce) = payload_with_nonce(hashes, recent_nonces);
            let r = (|| -> windows::core::Result<Win> {
                let data = BluetoothLEManufacturerData::new()?;
                data.SetCompanyId(APPLE_COMPANY_ID)?;
                let w = DataWriter::new()?;
                w.WriteBytes(&bytes)?;
                data.SetData(&w.DetachBuffer()?)?;
                let p = BluetoothLEAdvertisementPublisher::new()?;
                p.Advertisement()?.ManufacturerData()?.Append(&data)?;
                let e2 = err.clone();
                p.StatusChanged(&TypedEventHandler::<BluetoothLEAdvertisementPublisher, BluetoothLEAdvertisementPublisherStatusChangedEventArgs>::new(
                    move |_, args| {
                        if let Some(a) = args.as_ref() {
                            if a.Status()? == BluetoothLEAdvertisementPublisherStatus::Aborted {
                                *e2.lock().unwrap_or_else(|e| e.into_inner()) = format!("{:?}", a.Error()?);
                            }
                        }
                        Ok(())
                    },
                ))?;
                p.Start()?;
                Ok(Win { p })
            })();
            match r {
                Ok(w) => {
                    let began = Instant::now();
                    let deadline = began + START_WAIT;
                    loop {
                        let st = w.p.Status().unwrap_or(BluetoothLEAdvertisementPublisherStatus::Aborted);
                        // A brief Waiting is common during Start. If it persists,
                        // keep this exact publisher alive and poll it in the worker
                        // where Stop and Hold can interrupt the wait immediately.
                        let queued = MT7921_ONLY && st == BluetoothLEAdvertisementPublisherStatus::Waiting
                            && began.elapsed() >= TICK;
                        if st == BluetoothLEAdvertisementPublisherStatus::Started || queued {
                            if let Some(nonce) = next_nonce {
                                record_recent_nonce(recent_nonces, nonce);
                            }
                            return Ok(Box::new(w));
                        }
                        if st == BluetoothLEAdvertisementPublisherStatus::Aborted || Instant::now() >= deadline {
                            last = format!("{st:?}");
                            break;
                        }
                        std::thread::sleep(Duration::from_millis(100));
                    }
                    w.stop();
                }
                Err(e) => last = e.message().to_string(),
            }
            if attempt < START_TRIES {
                std::thread::sleep(Duration::from_secs(1));
            }
        }
        let why = err.lock().unwrap_or_else(|e| e.into_inner()).clone();
        let why = if why.is_empty() { String::new() } else { format!(" (error {why})") };
        Err(format!("Bluetooth did not start advertising, status {last}{why} after {START_TRIES} tries"))
    }
}

/// Keeps COM up for the life of the process. Each search has its own beacon
/// thread; once the last one ended, Windows unloaded the Bluetooth components
/// while the `windows` crate still held pointers into them, and the next search
/// crashed the engine.
#[cfg(windows)]
fn keep_com() {
    static KEEP: std::sync::Once = std::sync::Once::new();
    KEEP.call_once(|| {
        if let Err(e) = unsafe { windows::Win32::System::Com::CoIncrementMTAUsage() } {
            log::warn!("COM could not be kept running: {e}");
        }
    });
}

#[cfg(windows)]
fn start(
    hashes: &Option<String>,
    recent_nonces: &mut Vec<[u8; 2]>,
) -> Result<Box<dyn Publisher>, String> {
    keep_com();
    let _ = unsafe { windows::Win32::System::Com::CoInitializeEx(None, windows::Win32::System::Com::COINIT_MULTITHREADED) };
    win::start(hashes, recent_nonces)
}

#[cfg(not(windows))]
fn start(
    _hashes: &Option<String>,
    _recent_nonces: &mut Vec<[u8; 2]>,
) -> Result<Box<dyn Publisher>, String> {
    Err("Bluetooth advertising needs Windows".into())
}

fn pulse_needed(requested_epoch: u64, current_epoch: u64) -> bool {
    requested_epoch == current_epoch
}

fn should_rotate_before_nrpa(started_at: Option<Instant>, now: Instant) -> bool {
    started_at.is_some_and(|t| now.duration_since(t) >= PRE_NRPA_ROTATE)
}

fn run(
    rx: Receiver<Cmd>,
    ready: Sender<String>,
    looking: bool,
    standby_s: u64,
    signal: Signal,
    mut launch: impl FnMut(&mut Vec<[u8; 2]>) -> Result<Box<dyn Publisher>, String>,
) {
    let mut recent_nonces = Vec::new();
    let mut publisher = match launch(&mut recent_nonces) {
        Ok(p) => {
            signal.update(p.phase());
            let _ = ready.send("leased".into());
            Some(p)
        }
        Err(e) => {
            let _ = ready.send(e);
            return;
        }
    };
    let mut tried_extended = false;
    let mut is_looking = looking;
    let mut held = false;
    let standby = (standby_s > 0).then(|| Duration::from_secs(standby_s.min(86400)));
    let mut next_standby = standby.map(|d| Instant::now() + d);
    let mut failures = 0u32;
    let mut retry = Instant::now();
    loop {
        let mut requested = None;
        let mut restore_legacy = false;
        // Commands always interrupt the sleep. No health polling is needed
        // while the publisher is intentionally stopped.
        let tick = if held { Duration::from_secs(60) }
            else if is_looking { TICK } else { Duration::from_secs(2) };
        let wait = next_standby.filter(|_| !held && !is_looking)
            .map_or(tick, |t| t.saturating_duration_since(Instant::now()).min(tick));
        match rx.recv_timeout(wait) {
            Ok(Cmd::Stop) | Err(RecvTimeoutError::Disconnected) => break,
            Ok(Cmd::Pulse(req_epoch)) => requested = Some(req_epoch),
            Ok(Cmd::Extended(enable)) => {
                if !enable {
                    restore_legacy = signal.get().extended;
                } else if MT7921_ONLY && !tried_extended && is_looking && !held {
                    tried_extended = true;
                    if let Some(p) = publisher.as_ref().filter(|p| p.phase() == Phase::Waiting) {
                        if p.try_extended() {
                            signal.set_extended(true);
                            log::info!("AirDrop: trying extended BLE advertising after a persistent queue");
                        }
                    }
                }
            }
            Ok(Cmd::Hold(h)) => held = h,
            Ok(Cmd::Mode(l)) => is_looking = l,
            Err(RecvTimeoutError::Timeout) => {}
        }
        if held {
            if let Some(p) = publisher.take() {
                p.stop();
                signal.update(Phase::Paused);
                signal.set_extended(false);
            }
            continue;
        }
        let observed = publisher.as_ref().map(|p| p.phase());
        if let Some(phase) = observed {
            signal.update(phase);
            if phase == Phase::Waiting && !restore_legacy {
                // Retain our place even on a stale pulse or a standby timer.
                next_standby = standby.map(|d| Instant::now() + d);
                continue;
            }
        }
        // Check after observing the publisher so a delayed command cannot
        // interrupt a broadcast that started while we were sleeping.
        let mut pulse = restore_legacy || requested.is_some_and(|e| pulse_needed(e, signal.get().epoch));
        if !pulse && !is_looking && next_standby.is_some_and(|t| Instant::now() >= t) {
            pulse = true;
        }
        if !pulse && Instant::now() >= retry && observed != Some(Phase::Advertising) {
            pulse = true;
        }
        if pulse {
            if let Some(p) = publisher.take() {
                p.stop();
            }
            if signal.get().extended {
                log::info!("AirDrop: returning to standard Bluetooth advertising");
                signal.set_extended(false);
            }
            if observed == Some(Phase::Advertising) {
                signal.update(Phase::Paused);
            }
            // A genuine silent gap, so the next start is a rising edge.
            let until = Instant::now() + GAP;
            let mut stop = false;
            while Instant::now() < until {
                match rx.recv_timeout(until.saturating_duration_since(Instant::now())) {
                    Ok(Cmd::Stop) | Err(RecvTimeoutError::Disconnected) => {
                        stop = true;
                        break;
                    }
                    Ok(Cmd::Hold(h)) => held = h,
                    Ok(Cmd::Mode(l)) => is_looking = l,
                    Ok(Cmd::Pulse(_) | Cmd::Extended(_)) | Err(RecvTimeoutError::Timeout) => {}
                }
            }
            if stop {
                break;
            }
            if !held {
                match launch(&mut recent_nonces) {
                    Ok(p) => {
                        signal.update(p.phase());
                        publisher = Some(p);
                        failures = 0;
                        retry = Instant::now();
                    }
                    Err(e) => {
                        signal.update(if waits_for_room(&e) { Phase::Waiting } else { Phase::Unavailable });
                        failures = (failures + 1).min(6);
                        retry = Instant::now() + Duration::from_secs(1 << failures);
                        log::warn!("Bluetooth restart deferred: {e}");
                    }
                }
            }
            next_standby = standby.map(|d| Instant::now() + d);
        }
    }
    if let Some(p) = publisher {
        p.stop();
    }
    signal.update(Phase::Unavailable);
    signal.set_extended(false);
}

#[cfg(test)]
mod unit_tests {
    use super::*;

    // The worker runs on this thread with preloaded commands, no BLE hardware
    // or sleep. Each poll observes the next status on the *same* publisher.
    struct ScriptedPublisher {
        phases: std::cell::RefCell<std::vec::IntoIter<Phase>>,
        signal: Signal,
        stopped: Sender<Publication>,
    }
    impl Publisher for ScriptedPublisher {
        fn try_extended(&self) -> bool { true }
        fn phase(&self) -> Phase {
            let previous = self.signal.get();
            if previous.phase == Phase::Waiting {
                assert_eq!(previous.epoch, 0, "waiting alone cannot count as a wake");
            }
            self.phases.borrow_mut().next().expect("unexpected extra poll")
        }
        fn stop(&self) {
            self.stopped.send(self.signal.get()).unwrap();
        }
    }

    fn scripted_search(phases: Vec<Phase>, commands: &[Cmd]) -> Publication {
        let (tx, rx) = channel();
        for command in commands {
            tx.send(*command).unwrap();
        }
        tx.send(Cmd::Stop).unwrap();
        let (ready, ready_rx) = channel();
        let (stopped, stopped_rx) = channel();
        let signal = Signal::default();
        let mut publisher = Some(ScriptedPublisher {
            phases: std::cell::RefCell::new(phases.into_iter()),
            signal: signal.clone(),
            stopped,
        });
        run(rx, ready, true, 0, signal.clone(), |_| {
            Ok(Box::new(publisher.take().expect("duplicate publisher")))
        });
        assert_eq!(ready_rx.try_recv().unwrap(), "leased");
        let at_stop = stopped_rx.try_recv().unwrap();
        assert!(stopped_rx.try_recv().is_err());
        assert_eq!(signal.get().phase, Phase::Unavailable);
        at_stop
    }

    #[test]
    fn mt7921_extended_only_switches_a_waiting_publisher() {
        if !MT7921_ONLY { return; }
        let last = scripted_search(
            vec![Phase::Waiting, Phase::Waiting, Phase::Waiting, Phase::Advertising],
            &[Cmd::Extended(true), Cmd::Mode(true)],
        );
        assert!(last.extended && last.contended && last.phase == Phase::Advertising);
        let granted = scripted_search(
            vec![Phase::Waiting, Phase::Advertising, Phase::Advertising],
            &[Cmd::Extended(true)],
        );
        assert!(!granted.extended && granted.phase == Phase::Advertising);
    }

    #[test]
    fn mt7921_waiting_keeps_one_publisher_until_windows_starts_it() {
        let last = scripted_search(
            vec![Phase::Waiting, Phase::Waiting, Phase::Waiting, Phase::Advertising],
            &[Cmd::Pulse(0), Cmd::Mode(true), Cmd::Pulse(0)],
        );
        assert_eq!(last.phase, Phase::Advertising);
        assert!(last.contended && last.epoch > 0);
    }

    #[test]
    fn mt7921_stop_hold_and_abort_do_not_promote_waiting_to_started() {
        for last in [
            scripted_search(vec![Phase::Waiting], &[]),
            scripted_search(vec![Phase::Waiting], &[Cmd::Hold(true)]),
            scripted_search(vec![Phase::Waiting, Phase::Unavailable], &[Cmd::Mode(true)]),
        ] {
            assert_eq!(last.epoch, 0);
            assert_ne!(last.phase, Phase::Advertising);
        }
    }

    fn assert_type_five(p: &[u8]) {
        assert_eq!(p.len(), 20);
        assert_eq!(&p[..11], &[0x05, 0x12, 0, 0, 0, 0, 0, 0, 0, 0, 0x01]);
        assert_eq!(p[19], 0);
    }

    #[test]
    fn each_start_replaces_only_the_duplicate_hash() {
        let hashes = Some("1122334411225566".to_owned());
        let mut recent = Vec::new();
        for _ in 0..5 {
            let (p, next) = payload_with_nonce(&hashes, &recent);
            assert_type_five(&p);
            assert_eq!(&p[11..15], &[0x11, 0x22, 0x33, 0x44]);
            assert_eq!(&p[17..19], &[0x55, 0x66]);
            let nonce = [p[15], p[16]];
            assert_eq!(next, Some(nonce));
            assert!(!recent.contains(&nonce));
            record_recent_nonce(&mut recent, nonce);
            assert!(![[0, 0], [0x11, 0x22], [0x33, 0x44], [0x55, 0x66]].contains(&nonce));
        }
    }

    #[test]
    fn anonymous_or_invalid_hashes_still_make_a_type_five_payload() {
        for hashes in [None, Some("1234".to_owned()), Some("invalid".to_owned())] {
            let (p, next) = payload_with_nonce(&hashes, &[[1, 2]]);
            assert_type_five(&p);
            assert_eq!(next, None);
        }
    }

    #[test]
    fn only_a_queued_advertisement_waits_for_room() {
        let said = |s: &str| format!("Bluetooth did not start advertising, status BluetoothLEAdvertisementPublisherStatus({s}) after 3 tries");
        assert!(waits_for_room(&said("1")));
        assert!(!waits_for_room(&said("5")));
        assert!(!waits_for_room("Failed"));
    }

    #[test]
    fn a_successful_restart_satisfies_queued_pulses() {
        assert!(pulse_needed(7, 7));
        assert!(!pulse_needed(7, 8));
    }

    #[test]
    fn recent_nonces_keep_the_last_four_in_order() {
        let mut recent = Vec::new();
        let nonces = [[1, 0], [2, 0], [3, 0], [4, 0], [5, 0], [6, 0]];
        for (i, nonce) in nonces.into_iter().enumerate() {
            record_recent_nonce(&mut recent, nonce);
            assert_eq!(recent.as_slice(), &nonces[i.saturating_sub(3)..=i]);
        }
    }

    #[test]
    fn epoch_nonce_rejects_zero_reserved_and_recent_values() {
        let reserved = [[1, 2], [3, 4], [5, 6]];
        let recent = [[7, 8], [9, 10], [11, 12], [13, 14]];
        let mut candidates = [[0, 0]]
            .into_iter()
            .chain(reserved)
            .chain(recent)
            .chain([[15, 16], [17, 18]]);
        let nonce = pick_epoch_nonce(&reserved, &recent, || candidates.next().unwrap());
        assert_eq!(nonce, [15, 16]);
    }

    #[test]
    fn pre_nrpa_rotation_only_fires_after_deadline() {
        let start = Instant::now();
        let due = start + Duration::from_secs(14 * 60);
        let early = due - Duration::from_millis(1);
        assert!(!should_rotate_before_nrpa(Some(start), early));
        for now in [due, due + TICK] {
            assert!(should_rotate_before_nrpa(Some(start), now));
            assert!(!should_rotate_before_nrpa(None, now));
        }
        let mut slot = Some((2, start));
        clear_epoch_start(&mut slot, 1);
        assert_eq!(slot, Some((2, start)));
        clear_epoch_start(&mut slot, 2);
        assert_eq!(slot, None);
    }
}

#[cfg(all(test, windows))]
mod tests {
    use super::*;

    /// Needs a Bluetooth adapter: `cargo test -p nekodrop-airdrop -- --ignored beacon`.
    /// Windows unloads the Bluetooth components a while after the last COM thread
    /// ends; the second search then crashed the whole engine.
    #[test]
    #[ignore]
    fn the_beacon_starts_again_after_a_search_ended() {
        for _ in 0..2 {
            let before = BEACON_EPOCH.load(Ordering::Acquire);
            let b = Beacon::acquire(true);
            assert!(b.on, "{}", b.said);
            assert!(b.epoch() > before);
            drop(b);
            std::thread::sleep(Duration::from_secs(5));
        }
    }
}
