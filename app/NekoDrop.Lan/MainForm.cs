// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace NekoDrop.Lan;

internal sealed class MainForm : Form
{
    static readonly Color Ink = Color.FromArgb(21, 45, 64);
    static readonly Color Accent = Color.FromArgb(0, 105, 98);
    static readonly Color Muted = Color.FromArgb(58, 81, 98);
    static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "NekoDrop LAN");
    readonly ComboBox networks = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    readonly Label networkHint = Caption("");
    readonly Button refresh = Button("Refresh");
    readonly Button power = Button("Start sharing", true);
    readonly Label status = Caption("Sharing is off", 12, true);
    readonly Label devicesHint = Caption("");
    readonly ListBox list = new() { IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle };
    readonly TextBox manual = new() { PlaceholderText = "iPhone IPv4 address", MaxLength = 15 };
    readonly Button connect = Button("Connect");
    readonly Button qr = Button("Show QR code");
    readonly Button send = Button("Choose file to send", true);
    readonly Button cancel = Button("Cancel");
    readonly ProgressBar progress = new();
    readonly TextBox activity = new() { ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical,
        BackColor = Color.White, ForeColor = Muted, BorderStyle = BorderStyle.FixedSingle };
    readonly System.Windows.Forms.Timer poll = new() { Interval = 1000 };
    LanServer? server;
    CancellationTokenSource? lifetime;
    CancellationTokenSource? transfer;
    Adapter? active;
    bool switching, probing, checking, closing;
    int ticks;
    Adapter? Selected => networks.SelectedItem as Adapter;
    Peer? Target => list.SelectedItem as Peer;

    internal static Label Caption(string text, float size = 9.75f, bool strong = false) =>
        new() { Text = text, UseMnemonic = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = strong ? Ink : Muted, Font = new Font("Segoe UI", size, strong ? FontStyle.Bold : FontStyle.Regular) };

    internal static Button Button(string title, bool primary = false)
    {
        var b = new Button { Text = title, ForeColor = primary ? Color.White : Ink,
            BackColor = primary ? Accent : Color.FromArgb(226, 236, 241),
            FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand };
        b.FlatAppearance.BorderSize = 0;
        return b;
    }

    public MainForm()
    {
        Text = "NekoDrop LAN";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Font = new Font("Segoe UI", 10);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Color.FromArgb(247, 250, 252);
        ClientSize = new Size(662, 648);
        MinimumSize = new Size(580, 480);
        AutoScroll = true;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        void Place(Control control, int x, int y, int width, int height)
        {
            control.SetBounds(x, y, width, height);
            Controls.Add(control);
        }

        Place(Caption("NekoDrop LAN", 19, true), 22, 10, 280, 43);
        var badge = Caption("LocalSend  /  Windows + iPhone", 10, true);
        badge.ForeColor = Accent;
        badge.TextAlign = ContentAlignment.MiddleRight;
        Place(badge, 303, 15, 335, 34);
        Place(Caption("Use a trusted private network. Windows keeps control of your Wi-Fi driver."), 24, 52, 614, 25);
        Place(networks, 24, 88, 351, 30);
        Place(refresh, 385, 85, 94, 34);
        Place(power, 489, 85, 149, 34);
        Place(networkHint, 24, 120, 614, 46);
        status.ForeColor = Accent;
        Place(status, 24, 170, 614, 30);
        Place(devicesHint, 24, 201, 614, 46);
        Place(list, 24, 254, 614, 98);
        Place(send, 24, 363, 196, 36);
        Place(cancel, 230, 363, 95, 36);
        Place(progress, 340, 374, 298, 13);
        Place(Caption("Can't see your phone?", 11, true), 24, 415, 260, 27);
        Place(Caption("Scan the code with Camera, or enter the IP from your iPhone's Wi-Fi settings."), 24, 443, 614, 25);
        Place(qr, 24, 476, 168, 34);
        Place(manual, 208, 480, 291, 30);
        Place(connect, 510, 476, 128, 34);
        Place(Caption("Activity", 11, true), 24, 529, 208, 26);
        var open = Button("Open received files");
        Place(open, 436, 523, 202, 32);
        Place(activity, 24, 563, 614, 64);
        networks.Format += (_, e) =>
        {
            if (e.ListItem is Adapter a) e.Value = $"{a.Name}    {a.Address}    {a.Profile}";
        };
        list.Format += (_, e) =>
        {
            if (e.ListItem is Peer p) e.Value = $"{p.Alias}    ·    {p.Address}    ·    {p.Fingerprint[..12]}";
        };
        networks.FormattingEnabled = list.FormattingEnabled = true;
        networks.SelectedIndexChanged += (_, _) => UpdateUi();
        list.SelectedIndexChanged += (_, _) => UpdateUi();
        refresh.Click += async (_, _) => await RefreshNetworks();
        power.Click += async (_, _) => { if (server == null) await Start(); else await Stop(); };
        send.Click += async (_, _) => await Send();
        cancel.Click += (_, _) => transfer?.Cancel();
        qr.Click += async (_, _) => await Connect(true);
        connect.Click += async (_, _) => await Connect(false);
        open.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(Folder);
                Process.Start(new ProcessStartInfo(Folder) { UseShellExecute = true });
            }
            catch (Exception e) { Log("Could not open folder. " + e.Message); }
        };
        poll.Tick += async (_, _) =>
        {
            if (server == null || switching) return;
            RefreshDevices();
            if (++ticks % 5 == 0) await CheckNetwork();
        };
        Shown += async (_, _) =>
        {
            Log("On iPhone, open LocalSend and allow Local Network access. Keep the app open.");
            NetworkChange.NetworkAddressChanged += Changed;
            await RefreshNetworks();
        };
        FormClosing += async (_, e) =>
        {
            if (closing) return;
            if (switching) { e.Cancel = true; return; }
            if (server == null) return;
            e.Cancel = true;
            await Stop();
            closing = true;
            Close();
        };
        FormClosed += (_, _) =>
        {
            NetworkChange.NetworkAddressChanged -= Changed;
            poll.Dispose();
        };
        UpdateUi();
    }

    void OnUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(action); } catch (InvalidOperationException) { }
    }

    void Changed(object? sender, EventArgs e) => OnUi(async () => await CheckNetwork());

    async Task CheckNetwork()
    {
        var current = active;
        if (current == null || checking || switching) return;
        checking = true;
        try
        {
            var found = await Task.Run(Adapters.List).WaitAsync(TimeSpan.FromSeconds(6));
            if (active == current && !found.Contains(current)) await LostNetwork();
        }
        catch { if (active == current) await LostNetwork(); }
        finally { checking = false; }
    }

    async Task LostNetwork()
    {
        await Stop();
        Log("Network changed or could not be verified. Sharing stopped.");
        await RefreshNetworks();
    }

    async Task RefreshNetworks()
    {
        if (server != null || switching) return;
        switching = true;
        var selected = Selected;
        networks.Items.Clear();
        UpdateUi();
        networkHint.Text = "Checking Windows network profiles…";
        try
        {
            var found = await Task.Run(Adapters.List).WaitAsync(TimeSpan.FromSeconds(10));
            if (IsDisposed) return;
            networks.Items.AddRange(found);
            if (found.Length > 0)
                networks.SelectedIndex = selected != null && found.Contains(selected) ? Array.IndexOf(found, selected) : 0;
        }
        catch (Exception e) { Log("Network check failed. " + e.Message); }
        finally { switching = false; if (!IsDisposed) UpdateUi(); }
    }

    void UpdateUi()
    {
        bool running = server != null && !switching;
        bool busy = probing || transfer != null;
        networks.Enabled = refresh.Enabled = server == null && !switching;
        power.Text = server == null ? "Start sharing" : "Stop sharing";
        power.Enabled = !switching && (server != null || Selected?.Profile == "Private");
        send.Enabled = running && !busy && Target != null;
        cancel.Enabled = transfer != null;
        qr.Enabled = connect.Enabled = manual.Enabled = running && !busy;
        list.Enabled = running && !busy;
        networkHint.Text = Selected switch
        {
            null => "No eligible network. Connect to home Wi-Fi or Ethernet, then click Refresh.",
            { Profile: "Private" } a => $"LocalSend available over LAN. {a.AirDropHint} This edition uses LAN only.",
            { Profile: "Public" } => "Public network blocked. Only on a trusted home network, choose Private in Windows network properties and refresh.",
            _ => "Sharing needs a confirmed Private network. Check Windows network properties and refresh."
        };
        status.Text = running ? $"Receive as {server!.Name}   ·   {active!.Address}" : "Sharing is off";
        devicesHint.Text = !running ? "Start sharing to find devices. If Windows asks, allow private networks only. Each incoming transfer needs your approval."
            : list.Items.Count == 0 ? "No devices yet. Keep LocalSend open on the same network with encryption on. Check iPhone Local Network permission and guest Wi-Fi isolation."
            : "Select your iPhone below to send. To receive, select this PC in LocalSend on your iPhone. Verify the device before you approve.";
    }

    void Log(string text)
    {
        if (InvokeRequired) { OnUi(() => Log(text)); return; }
        if (IsDisposed) return;
        if (activity.TextLength > 12000) activity.Clear();
        activity.AppendText($"{DateTime.Now:HH:mm:ss}   {text}\r\n");
    }

    async Task Start()
    {
        if (Selected is not { Profile: "Private" } adapter || switching) return;
        switching = true;
        UpdateUi();
        lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        try
        {
            var available = await Task.Run(Adapters.List).WaitAsync(TimeSpan.FromSeconds(10));
            if (!available.Contains(adapter)) throw new IOException("Network changed. Refresh and try again.");
            active = adapter;
            server = new LanServer(adapter.Address, ip => !token.IsCancellationRequested && adapter.Allows(ip),
                Folder, Approve, Log);
            await server.StartAsync(token);
            server.Devices.Start();
            poll.Start();
            Log($"Listening on {adapter.Name}. Files go to Downloads\\NekoDrop LAN.");
        }
        catch (Exception e)
        {
            Log(e is IOException or SocketException
                ? "Cannot start on TCP 53317. Close other Windows LocalSend receivers, then refresh. " + e.Message
                : "Cannot start. " + e.Message);
            switching = false;
            await Stop();
        }
        finally { switching = false; UpdateUi(); }
    }

    async Task Stop()
    {
        if (switching) return;
        switching = true;
        poll.Stop();
        active = null;
        var old = server;
        server = null;
        lifetime?.Cancel();
        list.Items.Clear();
        UpdateUi();
        try { if (old != null) await old.DisposeAsync(); }
        catch (Exception e) { Log("While stopping. " + e.Message); }
        lifetime?.Dispose();
        lifetime = null;
        switching = false;
        UpdateUi();
        Log("Sharing stopped.");
    }

    void RefreshDevices(IPAddress? select = null)
    {
        if (server == null) return;
        var peers = server.Devices.Snapshot();
        if (select == null && list.Items.Cast<Peer>().SequenceEqual(peers)) return;
        var prior = Target;
        list.BeginUpdate();
        list.Items.Clear();
        list.Items.AddRange(peers);
        list.SelectedIndex = Array.FindIndex(peers, p => select != null ? p.Address.Equals(select) : p == prior);
        list.EndUpdate();
        UpdateUi();
    }

    async Task Connect(bool scan)
    {
        if (active is not { } adapter || server is not { } current || lifetime == null || probing) return;
        probing = true;
        UpdateUi();
        var ct = lifetime.Token;
        try
        {
            if (scan)
            {
                using var dialog = new PairForm(adapter, ct);
                if (dialog.ShowDialog(this) != DialogResult.OK || ct.IsCancellationRequested) return;
                manual.Text = dialog.Address?.ToString() ?? "";
            }
            if (!IPAddress.TryParse(manual.Text.Trim(), out var ip) || ip.ToString() != manual.Text.Trim() || !adapter.Allows(ip))
                throw new InvalidDataException("Enter the iPhone's IPv4 address on this private subnet.");
            Log("Contacting LocalSend…");
            await current.Devices.ProbeAsync(ip, ct);
            if (server != current) return;
            RefreshDevices(ip);
            Log("Check the device name and IP before sending.");
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Log("Connection failed. Open LocalSend on the phone and check port 53317. " + e.Message);
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        finally { probing = false; if (!IsDisposed) UpdateUi(); }
    }

    async Task Send()
    {
        if (Target is not { } peer || server is not { } current || lifetime == null || transfer != null) return;
        using var pick = new OpenFileDialog { Title = "Choose a file for your iPhone", CheckFileExists = true };
        if (pick.ShowDialog(this) != DialogResult.OK || current != server) return;
        var prompt = $"Send {Path.GetFileName(pick.FileName)} to {peer.Alias}?\n\nAddress   {peer.Address}\nCertificate   {peer.Fingerprint[..16]}…\n\nVerify the address on your iPhone. Device names can be copied.";
        if (MessageBox.Show(this, prompt, "Confirm recipient", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2) != DialogResult.Yes || server != current) return;
        transfer = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        UpdateUi();
        try
        {
            var size = new FileInfo(pick.FileName).Length;
            var report = new Progress<long>(done =>
            {
                if (transfer != null && !IsDisposed)
                    progress.Value = (int)Math.Clamp(done * 100.0 / Math.Max(1, size), 0, 100);
            });
            Log($"Waiting for {peer.Alias} to accept…");
            await current.Devices.SendAsync(peer, pick.FileName, report, transfer.Token);
            Log($"Sent {Path.GetFileName(pick.FileName)} to {peer.Alias}.");
        }
        catch (OperationCanceledException) { Log("Send cancelled or timed out."); }
        catch (Exception e) { Log("Send failed. " + e.Message); }
        finally
        {
            transfer.Dispose();
            transfer = null;
            if (!IsDisposed) { progress.Value = 0; UpdateUi(); }
        }
    }

    Task<bool> Approve(Offer offer, CancellationToken ct)
    {
        var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        OnUi(() =>
        {
            if (server == null || lifetime == null || ct.IsCancellationRequested) { reply.TrySetResult(false); return; }
            using var dialog = new OfferForm(offer);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, ct);
            using var registration = stop.Token.Register(() => OnUi(() => { if (!dialog.IsDisposed) dialog.Close(); }));
            bool accepted = dialog.ShowDialog(this) == DialogResult.OK && !stop.IsCancellationRequested;
            Log(accepted ? "Transfer accepted." : "Transfer declined or expired.");
            reply.TrySetResult(accepted);
        });
        return reply.Task;
    }
}
