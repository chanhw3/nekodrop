# NekoDrop LAN for iPhone and Windows

This portable edition uses [LocalSend v2](https://github.com/localsend/protocol) over an existing private network. Native AirDrop and its radio stack are excluded. The application reads adapter information for guidance and uses this fork's radio catalog. A match in the catalog cannot prove hardware support.

**Run only `NekoDrop-LAN.exe` for this edition.** The original setup program elsewhere in this repository can change drivers. This separate Windows x64 application does not install services, driver packages, firewall rules, trusted root certificates, startup tasks or updates. It cannot undo changes made by an earlier installation.

## First transfer

1. Use a trusted home router. Connect the iPhone by Wi-Fi and the PC by Wi-Fi or Ethernet on the same IPv4 subnet. On the PC, close the original NekoDrop client and any other LocalSend receiver to free port 53317. Leave the Windows firewall enabled.
2. Install **LocalSend** on the iPhone from the App Store via [localsend.org](https://localsend.org/). Allow Local Network access, leave encryption on and Quick Save off, and keep LocalSend in the foreground. The Windows app expects the default LocalSend port. It does not support PIN-protected receivers.
3. Launch the portable EXE as a normal user on Windows 10/11 x64. Choose your trusted **Private** adapter and click **Start sharing**. If Windows prompts for firewall access, allow Private networks only. No administrator access is needed to run the app. Managed firewalls may require an administrator to approve network access.
4. **iPhone to PC** — In LocalSend choose **Send**, select a small photo and tap the exact NekoDrop name displayed on the PC. Check the sender, address and files on Windows, then click **Accept**. Use **Open received files** to see the result in the NekoDrop LAN folder under your user profile's Downloads directory.
5. **PC to iPhone** — Select the iPhone in the list and click **Choose file to send**. Confirm the address matches Settings → Wi-Fi → ⓘ on the phone. Accept the file on iPhone. Send one file at a time from Windows.
6. Click **Stop sharing** or close the window when finished. A new session creates a new random device identity.

### 快速開始

將電腦和 iPhone 連到相同的家用網路。在 iPhone 安裝 LocalSend 並允許「區域網路」權限。電腦只需開啟 `NekoDrop-LAN.exe`，選擇受信任的私人網路並按 **Start sharing**。如果防火牆詢問，僅允許私人網路。請勿執行原版安裝程式。

- 手機傳電腦：在 LocalSend 選擇「傳送」，選取照片，再點選電腦顯示的 NekoDrop 名稱。核對來源後在電腦按 **Accept**。
- 電腦傳手機：在電腦選取手機並按 **Choose file to send**，確認裝置位址後在手機接受。
- 找不到手機：按 **Show QR code**，用 iPhone 相機掃描，核對數字後打開 LocalSend，再回電腦按 **Connect**。也可以輸入手機的 Wi-Fi IPv4 位址。

## If discovery fails

- Check the PC network profile in Windows Settings → Network & internet. Only use a Private profile on a network you control and trust. The app blocks Public, Domain and unidentified networks. It checks the profile periodically and stops if it loses the selected adapter. Virtual, VPN and unsupported adapters may be absent. Do not mark a public network Private for this purpose.
- Check iPhone Settings → Privacy & Security → Local Network → LocalSend. Guest isolation, certain VPN policies, firewalls and separate subnets can prevent connections. Automatic discovery uses multicast UDP 53317. Transfers use HTTPS on TCP 53317.
- If multicast is blocked, enter the iPhone's Wi-Fi IPv4 address and click **Connect** while LocalSend is open. This makes a direct LocalSend registration request. It does not scan the network.
- Alternatively, choose **Show QR code**. Scan with the iPhone Camera and open the local page. Match the six digits, open LocalSend on the phone and then click **Connect** on Windows. This optional two-minute one-use HTTP page on a temporary port only locates the phone's address. It cannot receive or send files. Its matching digits are a visual check, not authentication. If Safari or the firewall blocks the page, use manual IP entry instead. Never bypass a browser certificate warning.
- Running the original NekoDrop application in concurrent mode may leave Windows without a normal physical Wi-Fi interface. Use an existing Ethernet connection if available. This application never attempts to take or restore control of a card.

## Privacy and limits

Use a trusted LAN only. Nearby devices may see the session alias, IP address and public certificate fingerprint. Names and first-contact advertisements can be impersonated. Check the address and expected transfer on both screens. The app checks the receiver's TLS certificate against its advertised fingerprint, uses trust on first contact for manually entered addresses and never retries a file over plain HTTP. Each incoming offer needs explicit confirmation. Files are never opened automatically. Review downloaded files before opening them.

Receive up to 32 files and 2 GiB total per request. Common photos (including HEIC), videos (including MOV), audio, PDFs, plain text and DOCX/XLSX/PPTX are supported. Folders, archives, scripts and executables are excluded. An extension check cannot guarantee safe contents. Existing files are preserved. Completed files stay saved if a later item fails.

## Build and verify

Use .NET SDK 8.0.428 from the repository root. The EXE bundles the .NET 8 desktop and ASP.NET Core runtimes. No separately installed runtime is needed to run it. The executable is unsigned. Review source or build it yourself if trust or application control policies require that.

```powershell
dotnet restore app/NekoDrop.Lan --locked-mode
dotnet run --project app/NekoDrop.Lan.Tests -c Release
dotnet publish app/NekoDrop.Lan -c Release -r win-x64 --self-contained true --no-restore -o build/iphone-lan
Get-FileHash ./build/iphone-lan/NekoDrop-LAN.exe -Algorithm SHA256
```

Tests use loopback 127.0.0.1 and 127.0.0.2 on port 53317. The Windows-only `--smoke-test` flag checks the form, QR bitmap and adapter enumeration without starting a listener. A real iPhone transfer remains a separate hardware check.

The portable project lives in [app/NekoDrop.Lan](../app/NekoDrop.Lan) apart from the normal installer. See the repository [license](../LICENSE) and [QRCoder license](../app/NekoDrop.Lan/QRCoder-LICENSE.txt).
