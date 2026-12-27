// SPDX-License-Identifier: GPL-2.0-only
//! One-shot recovery for interrupted Wi-Fi handoffs. No discovery by model:
//! two adapters can have identical PCI or USB hardware IDs.
use crate::{card, storage, wlan_backup, wlan_ipv4, wlan_wake, SERVICE_NAME};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::{
    fs, io,
    path::{Path, PathBuf},
    process::Command,
    thread,
    time::{Duration, Instant},
};
#[cfg(windows)]
use std::os::windows::fs::OpenOptionsExt;
#[cfg(windows)]
use windows_service::{
    service::{ServiceAccess, ServiceState},
    service_manager::{ServiceManager, ServiceManagerAccess},
};

#[derive(Serialize, Deserialize)]
struct Owner {
    instance: String,
    hardware: String,
    vendor: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    original: Option<Original>,
}

#[derive(Serialize, Deserialize)]
struct Original {
    sha256: String,
    provider: String,
    service: String,
    radio: Option<bool>,
    connected: bool,
}

fn folder(base: &Path, instance: &str) -> PathBuf {
    let key = Sha256::digest(instance.to_ascii_uppercase().as_bytes());
    base.join(format!("handoff-{key:x}"))
}

fn matches_owner(o: &Owner, c: &card::CardInfo) -> bool {
    !o.instance.is_empty() && !o.hardware.is_empty()
        && o.instance.eq_ignore_ascii_case(&c.instance_id)
        && o.hardware.eq_ignore_ascii_case(&c.hardware_id)
}

fn read_owner(dir: &Path) -> io::Result<Owner> {
    storage::check(dir)?;
    let path = dir.join("owner.json");
    storage::check(&path)?;
    Ok(serde_json::from_slice(&fs::read(path)?)?)
}

fn vendor_path(name: &str, windows: &Path) -> Option<PathBuf> {
    let name = name.to_ascii_lowercase();
    if name.len() <= 4 || !name.ends_with(".inf")
        || !name.bytes().all(|b| b.is_ascii_alphanumeric() || b"_-.".contains(&b))
        || name.contains("..") || name.starts_with('.') {
        return None;
    }
    Some(windows.join("INF").join(name))
}

fn properties(dir: &Path, instance: &str, save: bool) -> io::Result<String> {
    let path = dir.join("advanced.json");
    storage::check(&path)?;
    if !save && !path.is_file() { return Ok(String::new()); }
    let windows = std::env::var_os("SystemRoot").ok_or(io::ErrorKind::NotFound)?;
    let mut cmd = Command::new(PathBuf::from(windows).join(r"System32\WindowsPowerShell\v1.0\powershell.exe"));
    cmd.args(["-NoProfile", "-NonInteractive", "-Command", include_str!("adapter_properties.ps1")])
        .env("ND_PNP", instance)
        .env("ND_RESTORE", if save { "" } else { "1" })
        .env("ND_PROPERTIES", &path);
    let out = storage::run(cmd, 15)?;
    if save {
        let rows: Vec<serde_json::Value> = serde_json::from_str(out.trim())?;
        storage::atomic(&path, &serde_json::to_vec(&rows)?)?;
    }
    Ok(out)
}

// Write the marker last, before exposing the card to the proxy. The legacy
// wlan-ipv4.json is for the current TAP; it must never select a physical NIC.
pub fn prepare(base: &Path, c: &card::CardInfo) -> io::Result<()> {
    if card::bound_to_proxy(c) { return Ok(()); }
    storage::check(base)?;
    let dir = folder(base, &c.instance_id);
    storage::secure_dir(&dir)?;
    let vendor = Path::new(&c.inf_path).file_name().and_then(|s| s.to_str())
        .ok_or(io::ErrorKind::InvalidData)?.to_owned();
    if vendor_path(&vendor, Path::new("")).is_none() || c.instance_id.is_empty() || c.hardware_id.is_empty() {
        return Err(io::ErrorKind::InvalidData.into());
    }
    let original = if crate::MT7921_ONLY {
        preflight_mt7921(base, c)?;
        let id = c.network_interface_id.ok_or(io::ErrorKind::NotConnected)?;
        Some(Original {
            sha256: original_hash(c, Path::new(&c.inf_path))?,
            provider: c.provider.clone(),
            service: c.service.clone(),
            radio: crate::wlan::software_radio_enabled(id),
            connected: crate::wlan::is_connected(id),
        })
    } else { None };
    for f in ["owner.json", "advanced.json", "wlan-ipv4.json"] {
        if crate::MT7921_ONLY && f == "owner.json" { continue; }
        let p = dir.join(f);
        storage::check(&p)?;
        if p.exists() { fs::remove_file(p)?; }
    }
    if let Some(id) = c.network_interface_id {
        wlan_ipv4::save(&dir, id)?;
        if let Err(e) = properties(&dir, &c.instance_id, true) {
            tracing::warn!("could not snapshot advanced Wi-Fi settings: {e}");
        }
    }
    if let Some(saved) = &original {
        // Properties are collected out of process. Windows Update could have
        // replaced the driver while the snapshot was being written.
        if card::find(Some(&c.instance_id)).as_ref() != Some(c)
            || original_hash(c, Path::new(&c.inf_path))? != saved.sha256
        {
            return Err(io::Error::other("MT7921 driver changed during backup"));
        }
    }
    let owner = Owner { instance: c.instance_id.clone(), hardware: c.hardware_id.clone(), vendor, original };
    storage::atomic(&dir.join("owner.json"), &serde_json::to_vec(&owner)?)
}

fn original_hash(c: &card::CardInfo, path: &Path) -> io::Result<String> {
    storage::check(path)?;
    let bytes = fs::read(path)?;
    if !card::vendor_inf_matches(&bytes, &c.profile) {
        return Err(io::Error::other("the original INF does not match this MT7921 network adapter"));
    }
    Ok(hex::encode(Sha256::digest(bytes)))
}

fn validate_vendor(c: &card::CardInfo, inf: &str) -> bool {
    card::is_mt7921(&c.instance_id)
        && c.profile.hardware_id().eq_ignore_ascii_case(&c.hardware_id)
        && crate::card_catalog::is_vendor_provider_match(&c.profile, &c.provider)
        && card::vendor_driver_started(Some(c), &c.instance_id, inf)
        && c.inf_path.eq_ignore_ascii_case(inf)
        && c.network_interface_id.is_some()
}

fn system_inf(name: &str) -> io::Result<PathBuf> {
    let windows = std::env::var_os("SystemRoot").ok_or(io::ErrorKind::NotFound)?;
    vendor_path(name, Path::new(&windows)).ok_or_else(|| io::ErrorKind::InvalidData.into())
}

// A replacement adapter with the same model must not mask a pending
// handoff for a different or missing PnP instance, including a damaged marker.
pub fn ensure_no_pending(base: &Path) -> io::Result<()> {
    storage::check(base)?;
    for entry in fs::read_dir(base)? {
        let entry = entry?;
        if !entry.file_name().to_string_lossy().to_ascii_lowercase().starts_with("handoff-") {
            continue;
        }
        storage::check(&entry.path())?;
        let marker = entry.path().join("owner.json");
        storage::check(&marker)?;
        if marker.try_exists()? {
            return Err(io::Error::other("unfinished Wi-Fi handback; preserve the recovery files"));
        }
    }
    Ok(())
}

pub fn preflight_mt7921(base: &Path, c: &card::CardInfo) -> io::Result<()> {
    ensure_no_pending(base)?;
    let name = Path::new(&c.inf_path).file_name().and_then(|s| s.to_str())
        .ok_or(io::ErrorKind::InvalidData)?;
    let path = system_inf(name)?;
    let current = card::find(Some(&c.instance_id)).ok_or(io::ErrorKind::NotFound)?;
    if !validate_vendor(c, &path.to_string_lossy()) || current != *c
        || !crate::wlan::interfaces().iter().any(|(id, _)| Some(*id) == c.network_interface_id)
    {
        return Err(io::Error::other("MT7921 requires a running Windows WLAN adapter with its original vendor driver"));
    }
    original_hash(c, &path)?;
    Ok(())
}

fn matches_original(o: &Owner, c: &card::CardInfo, inf: &str) -> bool {
    matches_owner(o, c) && o.original.as_ref().is_some_and(|original| {
        !card::bound_to_proxy(c)
            && !original.service.is_empty()
            && c.service.eq_ignore_ascii_case(&original.service)
            && c.provider.eq_ignore_ascii_case(&original.provider)
            && crate::card_catalog::is_vendor_provider_match(&c.profile, &c.provider)
            && c.inf_path.eq_ignore_ascii_case(inf)
    })
}

// Always use the per-instance marker, including after a crash. A newer matching
// driver, a shared WUDFRd service name or the global service.json cannot identify
// the driver that owned this particular adapter before the transfer.
// True only after successful verification and removal of a recorded handoff.
pub fn return_mt7921(
    base: &Path,
    c: &card::CardInfo,
    preferred: &str,
    require_probe: bool,
) -> io::Result<bool> {
    let dir = folder(base, &c.instance_id);
    storage::check(&dir)?;
    let current = || card::find(Some(&c.instance_id))
        .ok_or_else(|| io::Error::other("the recorded MT7921 is no longer present"));
    let device = current()?;
    if !card::is_mt7921(&device.instance_id) || !device.hardware_id.eq_ignore_ascii_case(&c.hardware_id) {
        return Err(io::Error::other("adapter changed during handback"));
    }
    let marker = dir.join("owner.json");
    storage::check(&marker)?;
    if !marker.try_exists()? && !card::bound_to_proxy(c) && !card::bound_to_proxy(&device) {
        // Idle boot, or failure before a handoff was prepared. Do not write settings.
        return Ok(false);
    }
    let owner = read_owner(&dir)?;
    let original = owner.original.as_ref().ok_or_else(|| io::Error::other("missing original MT7921 driver record"))?;
    let path = system_inf(&owner.vendor)?;
    let inf = path.to_string_lossy();
    if !matches_owner(&owner, &device) || original_hash(&device, &path)? != original.sha256 {
        return Err(io::Error::other("MT7921 identity or original INF changed; refusing to guess a replacement"));
    }
    restore_mt7921_binding(&owner, &device, &inf, require_probe, probe_mt7921, |instance, path| {
        card::bind_instance(instance, path, None).map_err(io::Error::other)
    })?;

    let start = Instant::now();
    let mut restarted = false;
    loop {
        if let Ok(now) = current() {
            if matches_original(&owner, &now, &inf) {
                if validate_vendor(&now, &inf) { break; }
                if now.problem == 10 && !restarted {
                    restarted = true;
                    card::restart(&owner.instance).map_err(io::Error::other)?;
                }
            }
        }
        if start.elapsed() >= Duration::from_secs(20) {
            return Err(io::Error::other("original MT7921 driver did not start; recovery record retained"));
        }
        thread::sleep(Duration::from_millis(250));
    }
    let cancel = || start.elapsed() >= Duration::from_secs(90);
    if !wlan_backup::restore_and_connect(base, &owner.instance, preferred, "", original.radio,
        original.connected, &cancel)
    {
        return Err(io::Error::other("MT7921 driver restored but WLAN recovery is incomplete"));
    }
    if !wlan_wake::restore(base, &owner.instance, &wlan_wake::Cim, &cancel) {
        return Err(io::Error::other("MT7921 wake settings not restored; recovery record retained"));
    }
    let final_card = current()?;
    let id = final_card.network_interface_id.ok_or(io::ErrorKind::NotConnected)?;
    if !validate_vendor(&final_card, &inf) || !matches_original(&owner, &final_card, &inf)
        || original_hash(&final_card, &path)? != original.sha256
        || !crate::wlan::interfaces().iter().any(|(i, _)| *i == id)
        || original.radio.is_some_and(|on| crate::wlan::software_radio_enabled(id) != Some(on))
    {
        return Err(io::Error::other("could not confirm the original Windows driver and WLAN interface"));
    }
    fs::remove_file(marker)?;
    Ok(true)
}

pub fn vendor_for(base: &Path, c: &card::CardInfo) -> Option<PathBuf> {
    let o = read_owner(&folder(base, &c.instance_id)).ok()?;
    if !matches_owner(&o, c) { return None; }
    vendor_path(&o.vendor, Path::new(&std::env::var_os("SystemRoot")?))
}

pub fn restore_settings(base: &Path, instance: &str, id: uuid::Uuid, cancel: &dyn Fn() -> bool) {
    let dir = folder(base, instance);
    let Ok(o) = read_owner(&dir) else { return };
    if cancel() || !o.instance.eq_ignore_ascii_case(instance) { return; }
    let Some(c) = card::find(Some(instance)) else { return };
    if !matches_owner(&o, &c) || c.network_interface_id != Some(id) || card::bound_to_proxy(&c) {
        return;
    }
    if let Err(e) = properties(&dir, instance, false) {
        tracing::warn!("could not restore advanced Wi-Fi settings: {e}");
    }
    if !cancel() { wlan_ipv4::restore(&dir, id, cancel); }
}

pub fn complete(base: &Path, instance: &str) {
    let dir = folder(base, instance);
    if read_owner(&dir).is_ok_and(|o| o.instance.eq_ignore_ascii_case(instance)) {
        let _ = fs::remove_file(dir.join("owner.json"));
    }
}

// A handle opened without sharing dies with the process, including on power
// loss. SCM can start between the status check and the bind: the service loop
// must take the same lease before it can touch any device.
#[cfg(not(windows))]
pub fn lease(_: &Path, _: Duration) -> io::Result<()> { Ok(()) }

#[cfg(windows)]
pub fn lease(base: &Path, wait: Duration) -> io::Result<fs::File> {
    storage::secure_dir(base)?;
    let p = base.join("radio-owner.lock");
    storage::check(&p)?;
    let start = Instant::now();
    loop {
        match fs::OpenOptions::new().create(true).truncate(false).write(true).share_mode(0).open(&p) {
            Err(e) if e.raw_os_error() == Some(32) && start.elapsed() < wait =>
                thread::sleep(Duration::from_millis(250)),
            result => return result,
        }
    }
}

#[cfg(not(windows))]
fn stopped() -> bool { false }

#[cfg(windows)]
fn stopped() -> bool {
    ServiceManager::local_computer(None::<&str>, ServiceManagerAccess::CONNECT)
        .and_then(|m| m.open_service(SERVICE_NAME, ServiceAccess::QUERY_STATUS))
        .and_then(|s| s.query_status())
        .is_ok_and(|s| s.current_state == ServiceState::Stopped)
}

fn eligible(owner: &Owner, c: &card::CardInfo, service_stopped: bool) -> bool {
    service_stopped && owned_proxy(owner, c)
}

fn owned_proxy(owner: &Owner, c: &card::CardInfo) -> bool {
    // WUDFRd and WinUSB are shared by unrelated drivers. A service
    // name alone is not proof of ownership for unattended recovery.
    matches_owner(owner, c)
        && !c.provider.is_empty()
        && c.provider.eq_ignore_ascii_case(&c.profile.proxy_provider)
        && card::bound_to_our_proxy(c)
}

fn restore_mt7921_binding(
    owner: &Owner,
    device: &card::CardInfo,
    inf: &str,
    require_probe: bool,
    probe: impl FnOnce(&str) -> io::Result<()>,
    bind: impl FnOnce(&str, &str) -> io::Result<()>,
) -> io::Result<()> {
    // Only a verified proxy is safe to probe. A stale PCIe fault flag can
    // survive the driver already being returned to Windows.
    if matches_original(owner, device, inf) {
        return Ok(());
    }
    if !owned_proxy(owner, device) {
        return Err(io::Error::other("unknown MT7921 driver; cannot safely hand it back"));
    }
    // A blind rebind after an interrupted session could hang Windows.
    if require_probe {
        probe(&owner.instance)?;
    }
    bind(&owner.instance, inf)
}

fn probe_mt7921(instance: &str) -> io::Result<()> {
    let engine = std::env::current_exe()?;
    let root = engine.parent().ok_or(io::ErrorKind::NotFound)?;
    let radio = root.join("radio").join("nekodrop-radio-mtk.exe");
    storage::check(&root.join("radio"))?;
    storage::check(&radio)?;
    let mut cmd = Command::new(radio);
    cmd.args(["--probe", "--instance", instance]);
    storage::run(cmd, 8).map(|_| ()).map_err(|_| {
        io::Error::other("MT7921 did not respond. Fully power off the PC before retrying recovery.")
    })
}

// Both CLI recovery routes hold the same exclusive lease as the service.
pub fn recover_stopped_mt7921(base: &Path) -> io::Result<()> {
    let c = card::find(None)
        .ok_or_else(|| io::Error::other("MT7921 missing or ambiguous; no adapter changed"))?;
    if !stopped() {
        return Err(io::Error::other("cannot confirm NekoDropService is stopped"));
    }
    // No running service can vouch for the last radio shutdown. Require a
    // successful probe if (and only if) our proxy still owns the adapter.
    return_mt7921(base, &c, "", true)?;
    let current = card::find(Some(&c.instance_id))
        .ok_or_else(|| io::Error::other("MT7921 missing after recovery"))?;
    preflight_mt7921(base, &current)
}

pub fn boot(base: &Path) -> io::Result<()> {
    if !stopped() {
        // Automatic services ordinarily own the radio when this task runs.
        // A pending marker must not silently count as successful recovery.
        return if crate::MT7921_ONLY { ensure_no_pending(base) } else { Ok(()) };
    }
    let _guard = lease(base, Duration::ZERO)?;
    let log = crate::service_log::ServiceLog::open(base.to_owned());
    if crate::MT7921_ONLY {
        let result = recover_stopped_mt7921(base).inspect_err(|e| {
            log.line(&format!("MT7921 boot recovery failed: {e}"));
        });
        log.close();
        return result;
    }
    let mut failures = 0;
    for entry in fs::read_dir(base)? {
        let entry = entry?;
        if !entry.file_name().to_string_lossy().starts_with("handoff-") || !entry.file_type()?.is_dir() {
            continue;
        }
        let Ok(o) = read_owner(&entry.path()) else { continue };
        if entry.path() != folder(base, &o.instance) { continue; }
        let Some(c) = card::find(Some(&o.instance)) else { continue };
        if !eligible(&o, &c, stopped()) { continue; }
        let Some(path) = vendor_for(base, &c) else { continue };
        if storage::check(&path).is_err() || !path.is_file() {
            log.line("boot recovery: original vendor INF unavailable");
            failures += 1;
            continue;
        }
        let inf = path.to_string_lossy();
        let raw = fs::read(&path)?;
        let text = String::from_utf8_lossy(&raw).replace('\0', "").to_ascii_lowercase();
        if text.contains(&c.profile.proxy_inf_stem().to_ascii_lowercase()) {
            log.line("boot recovery: refusing proxy as vendor INF");
            failures += 1;
            continue;
        }
        if !stopped() { break; }
        // SetupAPI builds a compatible driver list against this exact devnode.
        if card::bind_instance(&o.instance, &inf, None).is_err() {
            log.line("boot recovery: device-specific driver bind failed");
            failures += 1;
            continue;
        }
        let start = Instant::now();
        let cancel = || start.elapsed() >= Duration::from_secs(65);
        let mut restarted = false;
        loop {
            let current = card::find(Some(&o.instance));
            if card::vendor_driver_started(current.as_ref(), &o.instance, &inf) { break; }
            if !restarted && current.as_ref().is_some_and(|a| a.problem == 10 && !card::bound_to_proxy(a)) {
                restarted = true;
                let _ = card::restart(&o.instance);
            }
            if start.elapsed() >= Duration::from_secs(15) { break; }
            thread::sleep(Duration::from_millis(250));
        }
        if card::vendor_driver_started(card::find(Some(&o.instance)).as_ref(), &o.instance, &inf)
            && wlan_backup::restore_and_connect(base, &o.instance, "", "", None, false, &cancel) {
            wlan_wake::restore(base, &o.instance, &wlan_wake::Cim, &cancel);
            complete(base, &o.instance);
            log.line("boot recovery: returned the recorded adapter to Windows");
        } else {
            log.line("boot recovery: could not confirm Wi-Fi handback");
            failures += 1;
        }
    }
    if failures > 0 { return Err(io::Error::other("incomplete Wi-Fi recovery")); }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn mt7921_unresolved_marker_blocks_takeover_and_uninstall() {
        let scratch = tempfile::tempdir().unwrap();
        let base = scratch.path();
        let dir = folder(base, r"PCI\VEN_14C3&DEV_7961\missing");
        fs::create_dir(&dir).unwrap();
        ensure_no_pending(base).unwrap();
        fs::write(dir.join("owner.json"), b"damaged").unwrap();
        assert!(ensure_no_pending(base).is_err());
        assert!(dir.join("owner.json").exists());
    }

    #[test]
    fn mt7921_requires_exact_pci_id_instance_and_vendor_driver() {
        for wrong in [r"PCI\VEN_14C3&DEV_79610", r"PCI\VEN_14C3&DEV_7922",
            r"PCI\VEN_8086&DEV_7961", r"USB\VID_14C3&PID_7961"] {
            assert!(!card::is_mt7921(wrong), "{wrong}");
        }
        for dev in ["7961", "0608"] {
            let hw = format!(r"PCI\VEN_14C3&DEV_{dev}");
            let inf = r"C:\Windows\INF\oem14.inf";
            let raw = format!("[Version]\r\nClass = Net\r\n[Devices]\r\n%nic%=Install,{hw}&SUBSYS_01234567\r\n");
            let mut c = card::CardInfo {
                instance_id: format!(r"{hw}\1"), hardware_id: hw.clone(),
                service: "mtkwlex".into(), inf_path: inf.into(),
                profile: crate::card_catalog::match_active(&hw).unwrap(),
                provider: "MediaTek, Inc.".into(), problem: 0, started: true,
                network_interface_id: Some(uuid::Uuid::new_v4()),
            };
            assert!(card::vendor_inf_matches(raw.as_bytes(), &c.profile));
            assert!(!card::vendor_inf_matches(raw.replace("Net", "WinAwdlRadio").as_bytes(), &c.profile));
            let owner = Owner {
                instance: c.instance_id.clone(), hardware: hw.clone(), vendor: "oem14.inf".into(),
                original: Some(Original {
                    service: c.service.clone(), provider: c.provider.clone(),
                    sha256: hex::encode(Sha256::digest(raw.as_bytes())), radio: Some(true), connected: true,
                }),
            };
            assert!(matches_original(&owner, &c, inf) && validate_vendor(&c, inf));
            restore_mt7921_binding(&owner, &c, inf, true,
                |_| panic!("already returned to Windows"), |_, _| panic!("unexpected rebind")).unwrap();
            assert!(!matches_original(&owner, &c, r"C:\Windows\INF\oem15.inf"));
            c.problem = 10;
            assert!(!validate_vendor(&c, inf));
            c.problem = 0;
            c.instance_id = format!(r"{hw}\2");
            assert!(!matches_original(&owner, &c, inf));
            c.instance_id = owner.instance.clone();
            c.provider = c.profile.proxy_provider.clone();
            assert!(!matches_original(&owner, &c, inf));
            assert!(!validate_vendor(&c, inf));
            let failure = restore_mt7921_binding(&owner, &c, inf, true,
                |instance| {
                    assert_eq!(instance, owner.instance);
                    Err(io::ErrorKind::TimedOut.into())
                }, |_, _| panic!("must not bind an unresponsive card"));
            assert_eq!(failure.unwrap_err().kind(), io::ErrorKind::TimedOut);
            let mut bound = false;
            restore_mt7921_binding(&owner, &c, inf, true, |_| Ok(()), |instance, path| {
                assert_eq!(instance, owner.instance);
                assert_eq!(path, inf);
                bound = true;
                Ok(())
            }).unwrap();
            assert!(bound);
        }
    }

    #[test]
    fn boot_recovery_requires_matching_proxy_and_stopped_service() {
        let hw = r"PCI\VEN_8086&DEV_7E40";
        let profile = crate::card_catalog::match_active(hw).unwrap();
        let o = Owner { instance: format!(r"{hw}\1"), hardware: hw.into(), vendor: "oem12.inf".into(), original: None };
        let mut c = card::CardInfo {
            instance_id: o.instance.clone(), hardware_id: hw.into(), service: String::new(),
            provider: profile.proxy_provider.clone(), profile, problem: 0, inf_path: "oem72.inf".into(),
            started: false, network_interface_id: None,
        };
        assert!(!eligible(&o, &c, false));
        assert!(eligible(&o, &c, true));
        c.instance_id = format!(r"{hw}\2");
        assert!(!eligible(&o, &c, true));
        c.instance_id = o.instance.to_ascii_lowercase();
        c.service = "WUDFRd".into();
        c.provider = "Intel".into();
        assert!(!eligible(&o, &c, true));
        assert_eq!(folder(Path::new("."), &c.instance_id), folder(Path::new("."), &o.instance));
        for bad in [r"..\oem1.inf", r"C:\outside.inf", "oem.inf:stream", "foo.txt"] {
            assert!(vendor_path(bad, Path::new("C:/Windows")).is_none());
        }
    }

    #[test]
    #[cfg(windows)]
    fn exclusive_lease_is_released_on_close() {
        let d = storage::Scratch::new();
        let first = lease(&d.0, Duration::ZERO).unwrap();
        assert!(lease(&d.0, Duration::ZERO).is_err());
        drop(first);
        assert!(lease(&d.0, Duration::ZERO).is_ok());
    }
}
