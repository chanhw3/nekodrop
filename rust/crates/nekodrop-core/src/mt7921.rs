// SPDX-License-Identifier: GPL-2.0-only
//! Restrictions for the personal AirDrop-only build. Leave radio policy to the service.
use crate::{modules::Modules, settings::Settings};
use std::{net::Ipv6Addr, sync::LazyLock};

// Match only the live OWL INFO line emitted by WinAWDL's neighbor_add_rfc4291.
// Rebuild the address from the MAC rather than accepting a destination from text.
pub(crate) fn awdl_neighbor(line: &str) -> Option<(Ipv6Addr, u32)> {
    static NEIGHBOR: LazyLock<regex::Regex> = LazyLock::new(|| {
        regex::Regex::new(concat!(
            r"\Aawdld: (?:[01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9] INFO : peer ",
            r"([0-9a-f]{2}(?::[0-9a-f]{2}){5}) is reachable at ",
            r"(fe80::[0-9a-f:]{7,19})%([1-9][0-9]{0,9})\z",
        )).expect("valid WinAWDL neighbor format")
    });
    let fields = NEIGHBOR.captures(line)?;
    let scope = fields[3].parse::<i32>().ok()?; // WinAWDL prints a positive int.
    let mut mac = [0u8; 6];
    hex::decode_to_slice(fields[1].replace(':', ""), &mut mac).ok()?;
    if mac == [0; 6] || mac[0] & 1 != 0 {
        return None;
    }
    let [a, b, c, d, e, f] = mac;
    let x = u16::from_be_bytes([a ^ 2, b]);
    let y = u16::from_be_bytes([c, 0xff]);
    let z = u16::from_be_bytes([0xfe, d]);
    let w = u16::from_be_bytes([e, f]);
    // The daemon prints four explicit %x words, even when the first is zero.
    if &fields[2] != format!("fe80::{x:x}:{y:x}:{z:x}:{w:x}").as_str() {
        return None;
    }
    Some((Ipv6Addr::new(0xfe80, 0, 0, 0, x, y, z, w), scope as u32))
}

pub(crate) fn allowed_module(id: &str) -> bool {
    // Restrict optional modules to local presentation features.
    matches!(
        id.to_ascii_lowercase().as_str(),
        Modules::VIEW_RADAR | Modules::VIEW_LIST | Modules::VIEW_GRID
            | Modules::DRAG_FLOAT | Modules::FINDER | Modules::THEMES
    )
}

pub(crate) fn restrict(settings: &mut Settings) {
    settings.quick_share_on = false;
    settings.huawei_share_on = false;
    settings.xiaomi_share_on = false;
    settings.local_send_on = false;
    settings.mta_on = false;
    settings.mta_v1_on = false;
    settings.relay_on = false;
    settings.relay_rules.clear();
    settings.clash_link.clear();
    settings.plugin_settings = None;
    settings.apple_id_plus_on = false;
    settings.check_updates = false;
    settings.preview_updates = false;
    settings.ask = true;
    settings.auto_accept_mode = "off".into();
    settings.always_accept.clear();
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{persistence::AppPaths, runtime::CoreRuntime, MT7921_ONLY};
    use serde_json::json;

    #[test]
    fn mt7921_neighbor_requires_exact_live_line_and_matching_modified_eui64() {
        let line = "awdld: 12:24:39 INFO : peer 12:34:56:78:9a:bc is reachable at fe80::1034:56ff:fe78:9abc%16";
        assert_eq!(awdl_neighbor(line), Some(("fe80::1034:56ff:fe78:9abc".parse().unwrap(), 16)));
        let zero_word = "awdld: 00:00:00 INFO : peer 02:00:12:34:56:78 is reachable at fe80::0:12ff:fe34:5678%1";
        assert_eq!(awdl_neighbor(zero_word), Some(("fe80::12ff:fe34:5678".parse().unwrap(), 1)));
        for bad in [
            format!("radio: {line}"), format!("{line}\n"), format!("{line} extra"),
            line.replace("12:24:39", "24:00:00"), line.replace("INFO :", "DEBUG:"),
            line.replace("peer ", "peer\n"), line.replace("12:34:56", "12:34:55"),
            line.replace("fe80::", "2001::"), line.replace("fe80::", "ff02::"),
            line.replace("fe78", "fe79"), line.replace("%16", ""), line.replace("%16", "%0"),
            line.replace("%16", "%+2"), line.replace("%16", "%01"), line.replace("%16", "%2147483648"),
            line.replace("12:34:56", "13:34:56").replace("1034", "1134"),
            "awdld: 12:24:39 INFO : peer 00:00:00:00:00:00 is reachable at fe80::200:ff:fe00:0%1".into(),
        ] {
            assert!(awdl_neighbor(&bad).is_none(), "{bad}");
        }
    }

    #[test]
    fn mt7921_profile_keeps_airdrop_preferences_and_requires_confirmation() {
        let mut settings: Settings = serde_json::from_value(json!({
            "Discoverable": false, "Receive": "contacts", "AppleIdOn": true, "AppleIdPlusOn": true,
            "MediaFormat": "original", "Ask": false, "AutoAcceptMode": "everyone",
            "AlwaysAccept": ["phone|iPhone"], "CheckUpdates": true, "PreviewUpdates": true,
            "LocalSendOn": true, "QuickShareOn": true, "HuaweiShareOn": true,
            "XiaomiShareOn": true, "MtaOn": true, "MtaV1On": true, "RelayOn": true,
            "RelayRules": [{"From": "A", "To": "B"}], "ClashLink": "auto"
        })).unwrap();
        restrict(&mut settings);
        assert!(!settings.discoverable && settings.apple_id_on && !settings.apple_id_plus_on);
        assert_eq!(settings.receive, "contacts");
        assert_eq!(settings.media_format, "original");
        assert!(settings.ask && settings.always_accept.is_empty());
        assert_eq!(settings.auto_accept_mode, "off");
        assert!(!settings.check_updates && !settings.preview_updates);
        assert!(!settings.local_send_on && !settings.quick_share_on && !settings.huawei_share_on);
        assert!(!settings.xiaomi_share_on && !settings.mta_on && !settings.mta_v1_on);
        assert!(!settings.relay_on && settings.relay_rules.is_empty());
        assert!(settings.clash_link.is_empty());
        assert!(allowed_module("radar"));
        for id in ["LocalSend", "quickshare", "mta", "mtav1", "xiaomi", "huaweishare",
            "relay", "clash", "appleidplus", "unknown"] {
            assert!(!allowed_module(id), "{id}");
        }
    }

    #[test]
    fn mt7921_build_policy_isolates_settings_and_rejects_direct_starts() {
        let dir = tempfile::tempdir().unwrap();
        let paths = AppPaths::new(dir.path(), dir.path());
        let upstream = dir.path().join("settings.json");
        let profile = br#"{"DeviceName":"Other","Ask":false,"LocalSendOn":true}"#;
        std::fs::write(&upstream, profile).unwrap();
        let runtime = CoreRuntime::new(paths, vec![]);
        runtime.update_settings(&json!({
            "DeviceName": "Mine", "LocalSendOn": true, "Ask": false, "CheckUpdates": true
        })).unwrap();
        let settings = runtime.settings().unwrap();
        assert_eq!(settings.device_name, "Mine");
        assert_eq!(settings.local_send_on, !MT7921_ONLY);
        assert_eq!(settings.ask, MT7921_ONLY);
        assert_eq!(settings.check_updates, !MT7921_ONLY);
        assert_eq!(runtime.module_enabled("localsend"), !MT7921_ONLY);
        if MT7921_ONLY {
            assert_eq!(std::fs::read(upstream).unwrap().as_slice(), profile);
            let desktop = runtime.desktop_settings().unwrap();
            assert_eq!(desktop["Ask"], true);
            assert_eq!(desktop["AutoAcceptMode"], "off");
            assert_eq!(desktop["LocalSendOn"], false);
            for protocol in ["localsend", "quickshare", "mta", "mtav1", "xiaomi", "xiaomi-lyra",
                "huaweishare", "plugin:example"] {
                let error = runtime.protocol("protocol.start", &json!({"protocol": protocol})).unwrap_err();
                assert_eq!(error, "This build supports AirDrop only");
            }
        }
    }

    #[tokio::test]
    async fn mt7921_personal_updates_stop_before_fetching_or_staging() {
        use crate::updater::{self, CheckStatus, NumericVersion, Release};
        if !MT7921_ONLY {
            return;
        }
        let temp = tempfile::tempdir().unwrap();
        let result = updater::check_updates(true, &temp.path().join("cache.json")).await;
        assert_eq!(result.status, CheckStatus::Failed);
        assert!(result.release.is_none() && result.page_url.is_none());
        let release = Release {
            version: NumericVersion::parse("3.0.0").unwrap(),
            tag: "v3.0.0".into(),
            url: String::new(),
            sha256: String::new(),
            preview: false,
            page: String::new(),
        };
        let dest = temp.path().join("staging");
        assert!(updater::download_verified_installer(&release, "auto", &dest, None).await.is_err());
        assert!(!dest.exists());
    }
}
