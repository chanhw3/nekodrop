// SPDX-License-Identifier: GPL-2.0-only
using System.Net;
using QRCoder;
using static NekoDrop.Lan.MainForm;

namespace NekoDrop.Lan;

internal abstract class DialogForm : Form
{
    protected DialogForm(string title, int height)
    {
        Text = title;
        Font = new Font("Segoe UI", 10);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = MinimizeBox = false;
        BackColor = Color.White;
        ClientSize = new Size(480, height);
        var cancel = Button("Cancel");
        cancel.DialogResult = DialogResult.Cancel;
        Place(cancel, 190, height - 54, 120, 36);
        CancelButton = cancel;
    }

    protected void Place(Control control, int x, int y, int width, int height)
    {
        control.SetBounds(x, y, width, height);
        Controls.Add(control);
    }
}

internal sealed class OfferForm : DialogForm
{
    public OfferForm(Offer offer) : base("Incoming transfer", 415)
    {
        Place(Caption("Accept these files?", 16, true), 20, 10, 440, 42);
        Place(Caption($"{offer.Sender}   ·   {offer.Address}", 11, true), 20, 54, 440, 30);
        Place(Caption($"{offer.Names.Length} file(s)   ·   {offer.Bytes:N0} bytes   ·   Verify the sender first."), 20, 85, 440, 32);
        var names = new ListBox { HorizontalScrollbar = true, IntegralHeight = false };
        names.Items.AddRange(offer.Names);
        Place(names, 20, 125, 440, 158);
        Place(Caption("Only accept files you expected. Files are saved in Downloads\\NekoDrop LAN. This request expires after one minute."), 20, 291, 440, 58);
        var accept = Button("Accept", true);
        accept.DialogResult = DialogResult.OK;
        Place(accept, 325, 361, 135, 36);
        ((Button)CancelButton!).Text = "Decline";
        ActiveControl = (Button)CancelButton;
    }
}

internal sealed class PairForm : DialogForm
{
    readonly PictureBox picture = new() { SizeMode = PictureBoxSizeMode.Zoom };
    readonly Label hint = Caption("Opening a one-use address page…");
    readonly Label code = Caption("", 16, true);
    readonly Button connect = Button("Connect", true);
    public IPAddress? Address { get; private set; }

    public PairForm(Adapter adapter, CancellationToken ct) : base("Find iPhone by QR", 506)
    {
        Place(Caption("Scan with iPhone Camera", 16, true), 20, 10, 440, 42);
        Place(picture, 95, 50, 290, 290);
        Place(code, 20, 342, 440, 34);
        Place(hint, 20, 376, 440, 72);
        connect.Enabled = false;
        connect.DialogResult = DialogResult.OK;
        Place(connect, 325, 452, 135, 36);
        var closed = CancellationTokenSource.CreateLinkedTokenSource(ct);
        FormClosed += (_, _) => { closed.Cancel(); closed.Dispose(); picture.Image?.Dispose(); };
        Shown += async (_, _) =>
        {
            var token = closed.Token;
            using var registration = ct.Register(() =>
            {
                if (IsHandleCreated) BeginInvoke(Close);
            });
            try
            {
                await using var pairing = new Pairing(adapter.Address, adapter.Allows);
                var url = await pairing.StartAsync(token);
                if (token.IsCancellationRequested) return;
                picture.Image = MakeQr(url);
                hint.Text = "Open the link within 2 minutes. This page only locates the phone. No files are shared here.";
                Address = await pairing.WaitAsync(token);
                if (token.IsCancellationRequested) return;
                code.Text = $"Check code   {pairing.CheckCode}";
                hint.Text = $"Match the code and the phone address ({Address}). Open LocalSend on your iPhone, then click Connect.";
                connect.Enabled = true;
            }
            catch (Exception e)
            {
                if (IsDisposed || token.IsCancellationRequested) return;
                picture.Image?.Dispose();
                picture.Image = null;
                hint.Text = e is OperationCanceledException ? "The code expired. Close and try again." : "Try the manual address instead. " + e.Message;
            }
        };
    }

    internal static Bitmap MakeQr(string url)
    {
        using var data = QRCodeGenerator.GenerateQrCode(url, QRCodeGenerator.ECCLevel.M);
        using var qr = new PngByteQRCode(data);
        using var stream = new MemoryStream(qr.GetGraphic(8));
        using var original = new Bitmap(stream);
        return new Bitmap(original);
    }
}
