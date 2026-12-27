// SPDX-License-Identifier: GPL-2.0-only
//! Restrictions for the personal AirDrop-only build. Leave radio policy to the service.
use crate::{modules::Modules, settings::Settings};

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
