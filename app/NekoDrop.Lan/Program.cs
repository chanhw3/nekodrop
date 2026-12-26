// SPDX-License-Identifier: GPL-2.0-only
namespace NekoDrop.Lan;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        bool smoke = args is ["--smoke-test"];
        try
        {
            ApplicationConfiguration.Initialize();
            using var app = new MainForm();
            if (smoke)
            {
                // Exercise the packaged Windows UI, hardware catalog, WMI and QR
                // renderer without listening on a network or starting a transfer.
                _ = app.Handle;
                _ = Adapters.List();
                using var code = PairForm.MakeQr("http://127.0.0.1/example");
                return code.Width > 0 && Adapters.CatalogFamily(@"PCI\VEN_8086&DEV_2723") == "AX200" ? 0 : 1;
            }
            Application.Run(app);
            return 0;
        }
        catch (Exception ex)
        {
            if (!smoke) MessageBox.Show(ex.Message, "NekoDrop LAN", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}
