# NekoDrop for MT7921 and iPhone

Personal Windows x64 test build for [chanhw3/nekodrop](https://github.com/chanhw3/nekodrop/tree/feature/mt7921-airdrop). Use the iPhone’s built-in AirDrop. No iPhone app, Apple Account login or shared router is required.

## Before installing

- This build supports a single healthy MediaTek MT7921 with PCI ID `14C3:7961` or `14C3:0608`. Setup checks the hardware in Windows and stops if the adapter is ambiguous or already controlled by a proxy.
- **Wi-Fi disconnects while AirDrop uses the card.** Save work first. If available, connect Ethernet. Avoid a first test during a call, a remote session, a download or a Windows update.
- This is an unsigned installer from a personal fork. Compare the installer’s SHA-256 with the GitHub Actions run. Setup requires administrator rights. It updates an existing NekoDrop installation in place, installs a Windows service, a local driver-signing certificate in the machine Root and Trusted Publishers stores, and the NekoDrop register proxy package. It sets up inbound IPv6 link-local firewall rules for the engine. Do not disable Windows security features if setup is blocked.
- The proxy package stays installed between sessions. Starting AirDrop temporarily changes the **active** device driver. The service records the Windows driver first, checks the exact adapter and INF on return, then checks driver and WLAN status. Sleep, power loss, a Windows driver change or a hardware failure can interrupt recovery. A restored driver does not guarantee that the router will reconnect.

## Try a small photo

1. Close the previous NekoDrop app. If it still controls the card, use its restore shortcut first. Confirm the MediaTek adapter is working in Device Manager. Install `nekodrop-MT7921-AirDrop-Setup.exe`, then open **nekodrop** from Start.
2. Turn on Bluetooth and Wi-Fi on both devices. On the unlocked iPhone, turn off Personal Hotspot. Choose **Settings → General → AirDrop → Everyone for 10 Minutes**. Keep the devices nearby and the iPhone awake.
3. Select **Start AirDrop** in the Windows title bar. For iPhone → PC, open Photos, choose a small photo, tap **Share → AirDrop**, select the PC and approve the request in NekoDrop. For PC → iPhone, add a file in NekoDrop, choose your iPhone and accept on the phone. Approve only expected requests.
4. After the last transfer, decline or cancellation, allow about five seconds for the return to start, plus time for Windows to start its driver. Look for **Original MT7921 driver restored**. If discovery is empty, press **Return Wi-Fi**. An idle session also times out. Start another session for the other direction. Turn off Everyone when finished.

## If neither device appears

1. Keep **Photos → Share → AirDrop** open on the iPhone for about 20 seconds with the PC window visible. **Return Wi-Fi** means the radio started. The status under the radar shows the selected channel and whether the AirDrop process, AWDL IPv6 link or Bluetooth beacon is still pending. **AWDL traffic detected** means the adapter heard an Apple wireless discovery frame. It could be from another device.
2. **Bluetooth advertising queued** means Windows has not started the AirDrop beacon. Leave the window open. NekoDrop keeps one request queued and keeps listening on AWDL. Close other sharing apps you are not using. On Windows 10, if **Settings → System → Shared experiences → Nearby sharing** is on and unused, you can turn it off temporarily. Restore your preference after the test. No Windows sharing or Bluetooth settings are changed automatically.
3. Click **Return Wi-Fi**. Wait for **Original MT7921 driver restored**. Only if Bluetooth was broadcasting and the normal search heard no AWDL traffic, try **Start · ch. 6** once. This starts another native AirDrop session on 2.4 GHz and also interrupts Wi-Fi. The radio can follow a peer to a different channel. The button does not pin a channel for future sessions. Use **Return Wi-Fi** again when done.
4. Click **Diagnostics** above the radar, or press **Win + R**, enter `"%ProgramFiles%\nekodrop\report.cmd"` and press Enter. Accept the administrator prompt. This works after returning Wi-Fi. Look on the Desktop for `nekodrop-report-*.md`. Review **Bring-up** and **Discovery timeline** before sharing just those sections. Keep the separate full log private.

## If Wi-Fi does not return

1. If the app shows **Retry Wi-Fi**, retry once. Wait for recovery to finish before starting another transfer. Check **Device Manager → Network adapters → MediaTek Wi-Fi 6 MT7921 → Properties → Driver** against the original provider and version.
2. For emergency recovery, close NekoDrop and choose **Start → nekodrop → nekodrop - restore Windows Wi-Fi**. The personal recovery tool stops and disables the NekoDrop service and attempts to restore the recorded driver. It keeps the proxy package installed. After successful recovery you can re-enable and start the service in Windows Services. The recovery log is in `%ProgramData%\nekodrop\restore.log`.
3. If Windows reports Code 10 or the device disappears, save your work and fully power off the PC before trying recovery again. Keep the saved driver record and installed packages. Avoid deleting devices or forcing an unrelated driver. A missing or changed original INF may require the PC manufacturer's driver or support.

Optional read-only comparison in Windows PowerShell before and after a test, showing no serial numbers or network addresses.

```powershell
Get-CimInstance Win32_PnPSignedDriver |
  Where-Object { $_.DeviceID -match '^PCI\\VEN_14C3&DEV_(7961|0608)(&|\\|$)' } |
  Select-Object DeviceName,DriverProviderName,DriverVersion,InfName
```

## 繁體中文快速開始

此版本供 Windows x64 及單張 MT7921 測試使用。安裝程式未簽署，會以系統管理員權限更新原有的 nekodrop，安裝服務、在本機簽署驅動程式所需的信任憑證及代理驅動套件。**啟動 AirDrop 時一般 Wi-Fi 會中斷**。請先儲存工作，第一次測試時可接上有線網路。

1. 先結束舊版，確認裝置管理員中的 MediaTek 網卡正常。安裝後，從「開始」功能表開啟 nekodrop。
2. 開啟雙方的 Wi-Fi 和藍牙，關閉 iPhone 個人熱點。將 iPhone 的「設定 → 一般 → AirDrop」設為「所有人開放 10 分鐘」，保持螢幕開啟。
3. 在電腦按「啟動 AirDrop」。從 iPhone「照片 → 分享 → AirDrop」選電腦，或在電腦新增檔案並選 iPhone。只接受自己發出的邀請。
4. 最後一筆傳輸完成、拒絕或取消後，約五秒開始還原。請等到顯示「已還原 MT7921 原廠驅動程式」。找不到裝置時可按「還原 Wi-Fi」。反向測試請再按一次「啟動 AirDrop」。
5. 若還原失敗，按「重試還原 Wi-Fi」。仍有問題時請關閉程式，使用「開始 → nekodrop → nekodrop - restore Windows Wi-Fi」。緊急還原會停用服務。若網卡消失或出現代碼 10，請儲存工作並完全關機再開機。硬體異常或原始驅動遭更換時，無法保證自動還原成功。

### 雙方都找不到裝置時

1. 讓 iPhone 停留在「照片 → 分享 → AirDrop」約 20 秒，電腦也保持視窗開啟。「還原 Wi-Fi」只表示無線電已啟動。雷達下方會顯示頻道、AirDrop 程序、AWDL IPv6 連線或藍牙廣播狀態。「已收到 AWDL 訊號」可能來自其他裝置。
2. 若畫面顯示「藍牙廣播排隊中」，請保持視窗開啟。程式會保留同一個廣播請求並繼續接收 AWDL 訊號。可關閉其他暫時不用的分享程式。Windows 10 若開啟了「設定 → 系統 → 共用體驗 → 鄰近分享」且目前未使用，可暫時關閉，測試後恢復原設定。程式不會自行更改 Windows 的藍牙或分享設定。
3. 按「還原 Wi-Fi」，等到「已還原 MT7921 原廠驅動程式」。只有在藍牙已廣播、一般搜尋仍收不到 AWDL 訊號時，才需要試一次「啟動 · 頻道 6」。這會從 2.4 GHz 開始另一輪 AirDrop，Wi-Fi 也會暫時中斷。程式仍可跟隨對方切換頻道，下次不會固定使用頻道 6。測試完請再按「還原 Wi-Fi」。
4. 按雷達上方的「診斷報告」，或按 Win + R，輸入 `"%ProgramFiles%\nekodrop\report.cmd"` 後按 Enter，允許系統管理員提示。還原 Wi-Fi 後也能產生報告。桌面會出現 `nekodrop-report-*.md`。請先檢查內容，只分享「Bring-up」和「Discovery timeline」兩段，完整紀錄請自行保留。
