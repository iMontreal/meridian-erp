using System.Globalization;
using System.Text;
using MeridianERP.Core.Abstractions;
using MeridianERP.Core.Domain;
using MeridianERP.Core.Export;
using MeridianERP.Core.Licensing;
using MeridianERP.Infrastructure;

namespace MeridianERP.Desktop;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var tr = CultureInfo.GetCultureInfo("tr-TR");
        CultureInfo.CurrentCulture = tr;
        CultureInfo.CurrentUICulture = tr;
        CultureInfo.DefaultThreadCurrentCulture = tr;
        CultureInfo.DefaultThreadCurrentUICulture = tr;

        ApplicationConfiguration.Initialize();

        string? sqlConn = Environment.GetEnvironmentVariable("MERIDIAN_SQLSERVER");
        RelationalErpService erp = !string.IsNullOrWhiteSpace(sqlConn)
            ? new SqlServerErpService(sqlConn)
            : new SqliteErpService(SqliteErpService.DefaultDatabasePath);
        erp.EnsureSeeded();

        using var licenseGuard = new ErpLicenseGuard(
            licenseFilePath: Environment.GetEnvironmentVariable("MERIDIAN_AUTH_LICENSE") ?? ErpLicenseGuard.DefaultLicenseFile,
            authServerUrl: Environment.GetEnvironmentVariable("MERIDIAN_AUTH_URL"),
            requireLicense: string.Equals(Environment.GetEnvironmentVariable("MERIDIAN_AUTH_REQUIRED"), "1", StringComparison.Ordinal),
            allowSoftwareTpmFallback: true);

        int ssIdx = Array.FindIndex(args, a => string.Equals(a, "--screenshot", StringComparison.OrdinalIgnoreCase));
        if (ssIdx >= 0 && ssIdx + 1 < args.Length)
        {
            using var ssForm = new MainForm(erp, licenseGuard);
            ssForm.CaptureScreenshots(args[ssIdx + 1]);
            return;
        }

        Application.Run(new MainForm(erp, licenseGuard));
    }
}

internal sealed class MainForm : Form
{
    private static readonly Color Ink = Color.FromArgb(28, 39, 55);
    private static readonly Color Muted = Color.FromArgb(126, 138, 153);
    private static readonly Color Blue = Color.FromArgb(62, 112, 232);
    private static readonly Color Line = Color.FromArgb(231, 235, 241);
    private static readonly Color Canvas = Color.FromArgb(247, 249, 252);

    private readonly IErpService _erp;
    private readonly ErpLicenseGuard _license;
    private Panel _content = null!;
    private Label _licenseHeaderLabel = null!;
    private string _page = "Overview";

    public MainForm(IErpService erp, ErpLicenseGuard license)
    {
        _erp = erp;
        _license = license;
        Text = "Meridian ERP - TPM 2.0 Lisans Korumalı";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(1060, 700);
        Size = new Size(1320, 840);
        BackColor = Canvas;
        Font = new Font("Segoe UI", 9.5f);
        DoubleBuffered = true;

        BuildShell();
        var initialState = _license.GetState();
        ShowPage(initialState.Enforced && !initialState.Allowed ? "Licensing" : "Overview");
    }

    internal void CaptureScreenshots(string outputDir)
    {
        Directory.CreateDirectory(outputDir);
        Opacity = 0;
        ShowInTaskbar = false;
        Show();
        foreach (var (page, fileName) in new[] { ("Overview", "overview.png"), ("Purchasing", "purchasing.png"), ("Accounting", "accounting.png"), ("Licensing", "licensing.png") })
        {
            ShowPage(page);
            Application.DoEvents();
            using var bmp = new Bitmap(Width, Height);
            DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
            bmp.Save(Path.Combine(outputDir, fileName), System.Drawing.Imaging.ImageFormat.Png);
        }
        Close();
    }

    private void BuildShell()
    {
        var sidebar = new Panel
        {
            Dock = DockStyle.Left,
            Width = 236,
            BackColor = Color.White,
            Padding = new Padding(18, 22, 14, 16)
        };
        Controls.Add(sidebar);

        var logo = new Panel { Height = 46, Dock = DockStyle.Top };
        logo.Controls.Add(new Label
        {
            Text = "◈",
            ForeColor = Blue,
            Font = new Font("Segoe UI Symbol", 23, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(2, -2)
        });
        logo.Controls.Add(new Label
        {
            Text = "meridian",
            ForeColor = Ink,
            Font = new Font("Segoe UI", 17, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(39, 5)
        });
        sidebar.Controls.Add(logo);

        var nav = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 355,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(0, 18, 0, 0)
        };
        sidebar.Controls.Add(nav);

        var menu = new (string Key, string Title, string Icon)[]
        {
            ("Overview", "Genel Bakış", "▦"),
            ("Inventory", "Stok & Depolar", "▤"),
            ("SalesOrders", "Satış Siparişleri", "⇄"),
            ("Purchasing", "Satın Alma (P2P)", "⬇"),
            ("Movements", "Stok Hareketleri", "↕"),
            ("Accounting", "Muhasebe & Mizan", "∑"),
            ("Licensing", "Lisans & TPM 2.0", "⚿")
        };

        foreach (var (key, title, icon) in menu)
        {
            var btn = NavButton($"{icon}    {title}");
            btn.Click += (_, _) => ShowPage(key);
            nav.Controls.Add(btn);
        }

        var bottom = new Label
        {
            Text = "DEPOLAMA & GÜVENLİK\n\n  SQLite WAL / Çift Kayıt\n  AES-256-GCM + TPM 2.0",
            Dock = DockStyle.Bottom,
            Height = 84,
            ForeColor = Muted,
            Font = new Font("Segoe UI", 8.5f),
            TextAlign = ContentAlignment.MiddleLeft,
            UseMnemonic = false
        };
        sidebar.Controls.Add(bottom);

        var top = new Panel
        {
            Dock = DockStyle.Top,
            Height = 72,
            BackColor = Color.White,
            Padding = new Padding(28, 15, 28, 12)
        };
        Controls.Add(top);
        top.BringToFront();
        top.Controls.Add(new Label
        {
            Text = "Meridian Tedarik A.Ş.",
            AutoSize = true,
            ForeColor = Ink,
            Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
            Location = new Point(28, 24)
        });
        _licenseHeaderLabel = new Label
        {
            AutoSize = false,
            Width = 540,
            Height = 28,
            TextAlign = ContentAlignment.MiddleRight,
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            Location = new Point(top.Width - 570, 22)
        };
        top.Resize += (_, _) => _licenseHeaderLabel.Left = top.Width - _licenseHeaderLabel.Width - 28;
        top.Controls.Add(_licenseHeaderLabel);
        RefreshLicenseHeader();

        _content = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Canvas,
            Padding = new Padding(30, 22, 30, 22),
            AutoScroll = true
        };
        Controls.Add(_content);
        _content.BringToFront();
    }

    private void ShowPage(string name)
    {
        _page = name;
        _content.Controls.Clear();
        _content.SuspendLayout();

        var wrap = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            Width = 1000,
            BackColor = Canvas
        };
        _content.Controls.Add(wrap);

        RefreshLicenseHeader();

        var (title, subtitle) = name switch
        {
            "Overview" => ("Genel Bakış", "Depo değerlemesi, aktif siparişler ve muhasebe özeti."),
            "Inventory" => ("Stok & Depolar", "Çoklu depo stok bakiyeleri, rezervasyon ve depolar arası transfer."),
            "SalesOrders" => ("Satış Siparişleri", "Taslak -> Onay (Rezerve) -> Sevkiyat (SMMM) -> Fatura akışı."),
            "Purchasing" => ("Satın Alma (P2P)", "Sipariş -> Onay -> Mal Kabul -> 3-Yönlü Fatura Eşleştirme."),
            "Movements" => ("Stok Hareketleri", "Değiştirilemez depo giriş, çıkış, rezervasyon ve transfer defteri."),
            "Licensing" => ("Lisans & TPM 2.0 Güvenlik Kilidi", "AES-256-GCM mühürlü lisans doğrulama, HWID kimliği ve canlı kill-switch kontrolü."),
            _ => ("Muhasebe & Mizan", "Tek Düzen Hesap Planı yevmiye kayıtları, ters kayıt ve anlık mizan.")
        };

        var head = new Panel { Width = 1000, Height = 64, Margin = new Padding(0, 0, 0, 14) };
        head.Controls.Add(LabelText(title, 22, true));
        var sub = LabelText(subtitle, 10, false, Muted);
        sub.Location = new Point(0, 38);
        head.Controls.Add(sub);
        wrap.Controls.Add(head);

        if (!string.Equals(name, "Licensing", StringComparison.Ordinal))
        {
            string? reqMod = name switch
            {
                "Inventory" or "Movements" => "Inventory",
                "SalesOrders" => "Sales",
                "Purchasing" => "Purchasing",
                "Accounting" => "Accounting",
                _ => null
            };
            var licSt = _license.GetState();
            (bool allowed, string blockMsg) = reqMod is not null
                ? _license.AuthorizeModule(reqMod)
                : (!licSt.Enforced || licSt.Allowed ? (true, "OK") : (false, licSt.Message));
            if (!allowed)
            {
                BuildLicenseLockedBanner(wrap, blockMsg);
                _content.ResumeLayout();
                return;
            }
        }

        switch (name)
        {
            case "Overview": BuildOverview(wrap); break;
            case "Inventory": BuildInventory(wrap); break;
            case "SalesOrders": BuildSalesOrders(wrap); break;
            case "Purchasing": BuildPurchasing(wrap); break;
            case "Movements": BuildMovements(wrap); break;
            case "Licensing": BuildLicensing(wrap); break;
            default: BuildAccounting(wrap); break;
        }

        _content.ResumeLayout();
    }

    private void BuildOverview(FlowLayoutPanel wrap)
    {
        var summary = _erp.GetDashboardSummary();
        var row = new FlowLayoutPanel { Width = 1000, Height = 122, WrapContents = false };
        wrap.Controls.Add(row);

        AddMetric(row, "STOK DEĞERLEMESİ", summary.InventoryValuation.ToString("C0"), $"{summary.ProductCount} SKU · {summary.WarehouseCount} Depo", "◈");
        AddMetric(row, "SATIŞ CİROSU", summary.TotalRevenue.ToString("C0"), $"{summary.ActiveSalesOrderCount} aktif sipariş", "↗");
        AddMetric(row, "AÇIK SATIN ALMA", summary.OpenPurchaseOrderCount.ToString(), "P2P bekleyen sipariş", "⬇");
        AddMetric(row, "KRİTİK STOK", summary.LowStockCount.ToString(), summary.LowStockCount == 0 ? "Tüm stoklar yeterli" : "Alt sınırın altında", "⚠");

        var two = new FlowLayoutPanel { Width = 1000, Height = 340, WrapContents = false };
        wrap.Controls.Add(two);

        var ordersCard = Card(590, 325);
        ordersCard.Controls.Add(LabelText("Son Satış Siparişleri", 11.5f, true));
        var oGrid = MakeGrid(ordersCard, ["SİPARİŞ", "MÜŞTERİ", "DEPO", "DURUM", "BRÜT"], [95, 170, 85, 105, 100]);
        oGrid.Location = new Point(14, 48);
        oGrid.Size = new Size(560, 260);
        foreach (var o in _erp.GetSalesOrders().Take(6))
        {
            oGrid.Rows.Add(o.OrderNo, o.CustomerName, o.WarehouseCode, TurkishLabels.SalesStatus(o.Status), o.TotalGross.ToString("C"));
        }
        two.Controls.Add(ordersCard);

        var tbCard = Card(380, 325);
        tbCard.Controls.Add(LabelText("Anlık Mizan Özeti", 11.5f, true));
        var tbGrid = MakeGrid(tbCard, ["HESAP", "AD", "BORÇ", "ALACAK"], [55, 130, 80, 80]);
        tbGrid.Location = new Point(14, 48);
        tbGrid.Size = new Size(350, 260);
        foreach (var rowTb in _erp.GetTrialBalance())
        {
            tbGrid.Rows.Add(rowTb.AccountCode, rowTb.AccountName, rowTb.TotalDebit.ToString("N2"), rowTb.TotalCredit.ToString("N2"));
        }
        two.Controls.Add(tbCard);
    }

    private void BuildInventory(FlowLayoutPanel wrap)
    {
        var bar = new Panel { Width = 984, Height = 46, Margin = new Padding(0, 0, 0, 10) };
        var whBox = new ComboBox { Location = new Point(0, 8), Width = 200, DropDownStyle = ComboBoxStyle.DropDownList };
        whBox.Items.Add("TÜM DEPOLAR");
        foreach (var w in _erp.GetWarehouses())
        {
            whBox.Items.Add(w.Code);
        }
        whBox.SelectedIndex = 0;
        bar.Controls.Add(whBox);

        var btnTransfer = SmallButton("⇄ Depo Transferi");
        btnTransfer.Size = new Size(140, 36);
        btnTransfer.Location = new Point(680, 3);
        btnTransfer.Click += (_, _) => ShowTransferDialog();
        bar.Controls.Add(btnTransfer);

        var btnAdd = PrimaryButton("＋ Yeni Ürün");
        btnAdd.Size = new Size(140, 36);
        btnAdd.Location = new Point(834, 3);
        btnAdd.Click += (_, _) => ShowNewProductDialog();
        bar.Controls.Add(btnAdd);
        wrap.Controls.Add(bar);

        var card = Card(984, 460);
        var grid = MakeGrid(card, ["DEPO", "SKU", "ÜRÜN", "MEVCUT", "REZERVE", "KULLANILABİLİR", "SATIŞ", "MALİYET"], [85, 85, 220, 80, 80, 115, 110, 110]);
        grid.Location = new Point(12, 14);
        grid.Size = new Size(956, 430);
        wrap.Controls.Add(card);

        void Fill()
        {
            grid.Rows.Clear();
            var filterWh = whBox.SelectedIndex > 0 ? whBox.Text : null;
            var products = _erp.GetProducts().ToDictionary(p => p.Sku, StringComparer.OrdinalIgnoreCase);
            foreach (var b in _erp.GetStockBalances(filterWh))
            {
                products.TryGetValue(b.Sku, out var p);
                grid.Rows.Add(
                    b.WarehouseCode,
                    b.Sku,
                    p?.Name ?? b.Sku,
                    b.OnHand,
                    b.Reserved,
                    b.Available,
                    p?.UnitPrice.ToString("C") ?? "-",
                    p?.CostPrice.ToString("C") ?? "-");
            }
        }
        whBox.SelectedIndexChanged += (_, _) => Fill();
        Fill();
    }

    private void BuildSalesOrders(FlowLayoutPanel wrap)
    {
        var bar = new Panel { Width = 984, Height = 48, Margin = new Padding(0, 0, 0, 10) };
        DataGridView grid = null!;

        string? SelectedOrder() => grid.SelectedRows.Count > 0 ? grid.SelectedRows[0].Tag?.ToString() : null;
        void RunOrderAction(Func<string, SalesOrder> act)
        {
            var no = SelectedOrder();
            if (no is null) { MessageBox.Show(this, "Lütfen bir sipariş seçin."); return; }
            try { act(no); ShowPage("SalesOrders"); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "İşlem Hatası", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        var btnNew = PrimaryButton("＋ Yeni Sipariş");
        btnNew.Size = new Size(135, 36);
        btnNew.Location = new Point(0, 4);
        btnNew.Click += (_, _) => ShowNewOrderDialog();
        bar.Controls.Add(btnNew);

        var btnConfirm = SmallButton("Onayla (Rezerve)");
        btnConfirm.Size = new Size(135, 36);
        btnConfirm.Location = new Point(146, 4);
        btnConfirm.Click += (_, _) => RunOrderAction(no => _erp.ConfirmSalesOrder(no));
        bar.Controls.Add(btnConfirm);

        var btnShip = SmallButton("Sevk Et (SMMM)");
        btnShip.Size = new Size(125, 36);
        btnShip.Location = new Point(290, 4);
        btnShip.Click += (_, _) => RunOrderAction(no => _erp.ShipSalesOrder(no));
        bar.Controls.Add(btnShip);

        var btnInvoice = SmallButton("Faturala");
        btnInvoice.Size = new Size(100, 36);
        btnInvoice.Location = new Point(424, 4);
        btnInvoice.Click += (_, _) => RunOrderAction(no => _erp.InvoiceSalesOrder(no));
        bar.Controls.Add(btnInvoice);

        var btnCancel = SmallButton("İptal Et");
        btnCancel.Size = new Size(95, 36);
        btnCancel.Location = new Point(534, 4);
        btnCancel.Click += (_, _) => RunOrderAction(no => _erp.CancelSalesOrder(no));
        bar.Controls.Add(btnCancel);

        var btnUbl = SmallButton("e-Fatura XML");
        btnUbl.Size = new Size(125, 36);
        btnUbl.Location = new Point(638, 4);
        btnUbl.Click += (_, _) =>
        {
            var no = SelectedOrder();
            if (no is null) { MessageBox.Show(this, "Lütfen bir sipariş seçin.", "Uyarı", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            var order = _erp.GetSalesOrders().FirstOrDefault(o => o.OrderNo == no);
            if (order is null) return;
            try
            {
                var prodMap = _erp.GetProducts().ToDictionary(p => p.Sku, StringComparer.OrdinalIgnoreCase);
                string xml = SalesOrderUblExporter.GenerateUblXml(order, prodMap);
                using var sfd = new SaveFileDialog { Filter = "UBL-TR XML|*.xml", FileName = $"{order.OrderNo}-efatura.xml" };
                if (sfd.ShowDialog(this) == DialogResult.OK)
                {
                    File.WriteAllText(sfd.FileName, xml, new UTF8Encoding(false));
                    MessageBox.Show(this, $"e-Fatura XML kaydedildi:\n{sfd.FileName}", "UBL-TR 1.2", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "İşlem Hatası", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        bar.Controls.Add(btnUbl);

        wrap.Controls.Add(bar);

        var card = Card(984, 460);
        grid = MakeGrid(card, ["SİPARİŞ", "MÜŞTERİ", "DEPO", "DURUM", "KALEMLER", "NET", "KDV", "BRÜT"], [90, 175, 80, 100, 210, 95, 85, 100]);
        grid.Location = new Point(12, 14);
        grid.Size = new Size(956, 430);
        foreach (var o in _erp.GetSalesOrders())
        {
            var summary = string.Join(", ", o.Lines.Select(l => $"{l.Sku} x{l.Quantity}"));
            int idx = grid.Rows.Add(o.OrderNo, o.CustomerName, o.WarehouseCode, TurkishLabels.SalesStatus(o.Status), summary, o.TotalNet.ToString("C"), o.TotalVat.ToString("C"), o.TotalGross.ToString("C"));
            grid.Rows[idx].Tag = o.OrderNo;
        }
        wrap.Controls.Add(card);
    }

    private void BuildPurchasing(FlowLayoutPanel wrap)
    {
        var bar = new Panel { Width = 984, Height = 48, Margin = new Padding(0, 0, 0, 10) };
        DataGridView grid = null!;

        string? SelectedPo() => grid.SelectedRows.Count > 0 ? grid.SelectedRows[0].Tag?.ToString() : null;

        var btnNew = PrimaryButton("＋ Satın Alma Emri");
        btnNew.Size = new Size(155, 36);
        btnNew.Location = new Point(0, 4);
        btnNew.Click += (_, _) => ShowNewPoDialog();
        bar.Controls.Add(btnNew);

        var btnApprove = SmallButton("Onayla");
        btnApprove.Size = new Size(95, 36);
        btnApprove.Location = new Point(165, 4);
        btnApprove.Click += (_, _) =>
        {
            var no = SelectedPo();
            if (no is null) { MessageBox.Show(this, "Lütfen listeden bir satınalma emri seçin.", "Uyarı", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            try { _erp.ApprovePurchaseOrder(no); ShowPage("Purchasing"); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "İşlem Hatası", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        bar.Controls.Add(btnApprove);

        var btnReceive = SmallButton("Tam Mal Kabul");
        btnReceive.Size = new Size(125, 36);
        btnReceive.Location = new Point(268, 4);
        btnReceive.Click += (_, _) =>
        {
            var no = SelectedPo();
            if (no is null) { MessageBox.Show(this, "Lütfen listeden bir satınalma emri seçin.", "Uyarı", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            var po = _erp.GetPurchaseOrders().FirstOrDefault(p => p.PoNo == no);
            if (po is null) return;
            var lines = po.Lines.Where(l => l.OrderedQty > l.ReceivedQty)
                .Select(l => new GoodsReceiptLine(l.Sku, l.OrderedQty - l.ReceivedQty))
                .ToList();
            if (lines.Count == 0)
            {
                MessageBox.Show(this, $"{no} numaralı satınalma emrinin tüm kalemleri zaten teslim alınmış.", "Bilgi", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try
            {
                _erp.ReceivePurchaseOrder(no, lines);
                ShowPage("Purchasing");
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "İşlem Hatası", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        bar.Controls.Add(btnReceive);

        var btnInv = SmallButton("Fatura Eşleştir (Üçlü)");
        btnInv.Size = new Size(170, 36);
        btnInv.Location = new Point(402, 4);
        btnInv.Click += (_, _) =>
        {
            var no = SelectedPo();
            if (no is null) { MessageBox.Show(this, "Lütfen listeden bir satınalma emri seçin.", "Uyarı", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            var po = _erp.GetPurchaseOrders().FirstOrDefault(p => p.PoNo == no);
            if (po is null) return;
            var lines = po.Lines.Where(l => l.ReceivedQty > l.InvoicedQty)
                .Select(l => new VendorInvoiceLine(l.Sku, l.ReceivedQty - l.InvoicedQty, l.UnitCost, l.VatRate))
                .ToList();
            if (lines.Count == 0)
            {
                MessageBox.Show(this, $"{no} numaralı satınalma emri için faturalanacak açık mal kabul kalemi bulunmuyor.", "Bilgi", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try
            {
                _erp.PostVendorInvoice(no, "FAT-" + Random.Shared.Next(1000, 9999), lines);
                ShowPage("Purchasing");
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "İşlem Hatası", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        bar.Controls.Add(btnInv);
        wrap.Controls.Add(bar);

        var card = Card(984, 460);
        grid = MakeGrid(card, ["EMİR NO", "TEDARİKÇİ", "DEPO", "DURUM", "KALEMLER"], [90, 210, 85, 145, 410]);
        grid.Location = new Point(12, 14);
        grid.Size = new Size(956, 430);
        foreach (var po in _erp.GetPurchaseOrders())
        {
            var summary = string.Join(", ", po.Lines.Select(l => $"{l.Sku} (Sip:{l.OrderedQty} Kab:{l.ReceivedQty} Fat:{l.InvoicedQty})"));
            int idx = grid.Rows.Add(po.PoNo, po.SupplierName, po.WarehouseCode, TurkishLabels.PurchaseStatus(po.Status), summary);
            grid.Rows[idx].Tag = po.PoNo;
        }
        wrap.Controls.Add(card);
    }

    private void BuildMovements(FlowLayoutPanel wrap)
    {
        var bar = new Panel { Width = 984, Height = 44, Margin = new Padding(0, 0, 0, 8) };
        var btnCsv = SmallButton("CSV Dışa Aktar");
        btnCsv.Size = new Size(130, 34);
        btnCsv.Location = new Point(850, 4);
        btnCsv.Click += (_, _) => ExportMovementsCsv();
        bar.Controls.Add(btnCsv);
        wrap.Controls.Add(bar);

        var card = Card(984, 465);
        var grid = MakeGrid(card, ["TARİH", "DEPO", "SKU", "TİP", "STOK Δ", "REZERVE Δ", "BELGE", "NOT"], [140, 80, 85, 130, 75, 85, 95, 240]);
        grid.Location = new Point(12, 14);
        grid.Size = new Size(956, 435);
        foreach (var m in _erp.GetStockMovements(limit: 300))
        {
            grid.Rows.Add(m.CreatedAtUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm"), m.WarehouseCode, m.Sku, TurkishLabels.Movement(m.Type), m.QuantityDelta, m.ReservedDelta, m.ReferenceNo, m.Note);
        }
        wrap.Controls.Add(card);
    }

    private void BuildAccounting(FlowLayoutPanel wrap)
    {
        var tb = _erp.GetTrialBalance();
        var totD = tb.Sum(r => r.TotalDebit);
        var totC = tb.Sum(r => r.TotalCredit);

        var banner = LabelText($"Toplam Borç: {totD:C2}   |   Toplam Alacak: {totC:C2}   |   Fark: {(totD - totC):C2}", 10.5f, true, totD == totC ? Color.FromArgb(24, 134, 86) : Color.Firebrick);
        banner.Margin = new Padding(0, 0, 0, 12);
        wrap.Controls.Add(banner);

        var jCard = Card(984, 280);
        jCard.Controls.Add(LabelText("Yevmiye Fişleri", 11.5f, true));
        var jGrid = MakeGrid(jCard, ["FİŞ NO", "TARİH", "KAYNAK", "BELGE", "AÇIKLAMA", "SATIRLAR"], [90, 135, 110, 95, 220, 290]);
        jGrid.Location = new Point(12, 42);
        jGrid.Size = new Size(956, 222);
        foreach (var j in _erp.GetJournalEntries(100))
        {
            var lineText = string.Join(" | ", j.Lines.Select(l => l.Debit > 0 ? $"{l.AccountCode} B:{l.Debit:N2}" : $"{l.AccountCode} A:{l.Credit:N2}"));
            jGrid.Rows.Add(j.EntryNo, j.EntryDateUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm"), TurkishLabels.JournalSource(j.SourceType), j.SourceNo, j.Description, lineText);
        }
        wrap.Controls.Add(jCard);

        var mCard = Card(984, 230);
        mCard.Controls.Add(LabelText("Mizan", 11.5f, true));
        var mGrid = MakeGrid(mCard, ["HESAP KODU", "HESAP ADI", "TİP", "BORÇ", "ALACAK", "BAKİYE"], [105, 260, 110, 145, 145, 145]);
        mGrid.Location = new Point(12, 42);
        mGrid.Size = new Size(956, 175);
        foreach (var r in tb)
        {
            mGrid.Rows.Add(r.AccountCode, r.AccountName, TurkishLabels.Account(r.Type), r.TotalDebit.ToString("N2"), r.TotalCredit.ToString("N2"), r.NetBalance.ToString("N2"));
        }
        wrap.Controls.Add(mCard);
    }

    private void ShowTransferDialog()
    {
        var warehouses = _erp.GetWarehouses().Select(w => w.Code).ToArray();
        var products = _erp.GetProducts().Select(p => p.Sku).ToArray();
        if (warehouses.Length < 2 || products.Length == 0) return;

        using var d = new Form { Text = "Depolar Arası Transfer", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(360, 270), BackColor = Color.White };
        var from = new ComboBox { Location = new Point(20, 35), Width = 315, DropDownStyle = ComboBoxStyle.DropDownList }; from.Items.AddRange(warehouses); from.SelectedIndex = 0;
        var to = new ComboBox { Location = new Point(20, 88), Width = 315, DropDownStyle = ComboBoxStyle.DropDownList }; to.Items.AddRange(warehouses); to.SelectedIndex = 1;
        var sku = new ComboBox { Location = new Point(20, 141), Width = 315, DropDownStyle = ComboBoxStyle.DropDownList }; sku.Items.AddRange(products); sku.SelectedIndex = 0;
        var qty = new NumericUpDown { Location = new Point(20, 192), Width = 315, Minimum = 1, Maximum = 10000, Value = 1 };
        d.Controls.AddRange([
            new Label { Text = "Kaynak Depo", Location = new Point(20, 16), AutoSize = true }, from,
            new Label { Text = "Hedef Depo", Location = new Point(20, 69), AutoSize = true }, to,
            new Label { Text = "SKU", Location = new Point(20, 122), AutoSize = true }, sku,
            new Label { Text = "Adet", Location = new Point(20, 173), AutoSize = true }, qty
        ]);
        var ok = PrimaryButton("Transfer Et");
        ok.Location = new Point(195, 224);
        ok.Click += (_, _) =>
        {
            try { _erp.TransferStock(from.Text, to.Text, sku.Text, (int)qty.Value, "TRF-" + Random.Shared.Next(100, 999)); d.Close(); ShowPage("Inventory"); }
            catch (Exception ex) { MessageBox.Show(d, ex.Message, "İşlem Hatası", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        d.Controls.Add(ok);
        d.ShowDialog(this);
    }

    private void ShowNewProductDialog()
    {
        using var d = new Form { Text = "Yeni Ürün", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(360, 340), BackColor = Color.White };
        var sku = new TextBox { Location = new Point(20, 35), Width = 315, Text = "MR-" + Random.Shared.Next(2000, 9999) };
        var name = new TextBox { Location = new Point(20, 85), Width = 315 };
        var price = new TextBox { Location = new Point(20, 135), Width = 150, Text = "1000" };
        var cost = new TextBox { Location = new Point(185, 135), Width = 150, Text = "600" };
        var initQty = new NumericUpDown { Location = new Point(20, 185), Width = 315, Minimum = 0, Maximum = 100000, Value = 10 };
        d.Controls.AddRange([
            new Label { Text = "SKU", Location = new Point(20, 16), AutoSize = true }, sku,
            new Label { Text = "Ürün Adı", Location = new Point(20, 66), AutoSize = true }, name,
            new Label { Text = "Satış Fiyatı / Maliyet", Location = new Point(20, 116), AutoSize = true }, price, cost,
            new Label { Text = "IST-MRK Açılış Stoğu", Location = new Point(20, 166), AutoSize = true }, initQty
        ]);
        var ok = PrimaryButton("Kaydet");
        ok.Location = new Point(195, 280);
        ok.Click += (_, _) =>
        {
            if (!decimal.TryParse(price.Text, out var p) || !decimal.TryParse(cost.Text, out var c)) return;
            try
            {
                _erp.UpsertProduct(new Product(sku.Text, name.Text, "Genel", p, c, 0.20m, 5));
                if (initQty.Value > 0) _erp.AdjustStock("IST-MRK", sku.Text, (int)initQty.Value, "OPEN", "Yeni ürün açılış");
                d.Close();
                ShowPage("Inventory");
            }
            catch (Exception ex) { MessageBox.Show(d, ex.Message, "İşlem Hatası", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        d.Controls.Add(ok);
        d.ShowDialog(this);
    }

    private void ShowNewOrderDialog()
    {
        var warehouses = _erp.GetWarehouses().Select(w => w.Code).ToArray();
        var products = _erp.GetProducts().Select(p => p.Sku).ToArray();
        if (warehouses.Length == 0 || products.Length == 0) return;

        using var d = new Form { Text = "Yeni Satış Siparişi", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(360, 270), BackColor = Color.White };
        var cust = new TextBox { Location = new Point(20, 35), Width = 315 };
        var wh = new ComboBox { Location = new Point(20, 88), Width = 315, DropDownStyle = ComboBoxStyle.DropDownList }; wh.Items.AddRange(warehouses); wh.SelectedIndex = 0;
        var sku = new ComboBox { Location = new Point(20, 141), Width = 315, DropDownStyle = ComboBoxStyle.DropDownList }; sku.Items.AddRange(products); sku.SelectedIndex = 0;
        var qty = new NumericUpDown { Location = new Point(20, 192), Width = 315, Minimum = 1, Maximum = 10000, Value = 1 };
        d.Controls.AddRange([
            new Label { Text = "Müşteri", Location = new Point(20, 16), AutoSize = true }, cust,
            new Label { Text = "Depo", Location = new Point(20, 69), AutoSize = true }, wh,
            new Label { Text = "SKU", Location = new Point(20, 122), AutoSize = true }, sku,
            new Label { Text = "Adet", Location = new Point(20, 173), AutoSize = true }, qty
        ]);
        var ok = PrimaryButton("Taslak Oluştur");
        ok.Location = new Point(195, 224);
        ok.Click += (_, _) =>
        {
            try { _erp.CreateSalesOrder(cust.Text, wh.Text, [(sku.Text, (int)qty.Value)]); d.Close(); ShowPage("SalesOrders"); }
            catch (Exception ex) { MessageBox.Show(d, ex.Message, "İşlem Hatası", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        d.Controls.Add(ok);
        d.ShowDialog(this);
    }

    private void ShowNewPoDialog()
    {
        var warehouses = _erp.GetWarehouses().Select(w => w.Code).ToArray();
        var products = _erp.GetProducts().ToList();
        if (warehouses.Length == 0 || products.Count == 0) return;

        using var d = new Form { Text = "Yeni Satın Alma Emri", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(360, 270), BackColor = Color.White };
        var sup = new TextBox { Location = new Point(20, 35), Width = 315, Text = "Tekno Tedarik A.Ş." };
        var wh = new ComboBox { Location = new Point(20, 88), Width = 315, DropDownStyle = ComboBoxStyle.DropDownList }; wh.Items.AddRange(warehouses); wh.SelectedIndex = 0;
        var sku = new ComboBox { Location = new Point(20, 141), Width = 315, DropDownStyle = ComboBoxStyle.DropDownList }; sku.Items.AddRange(products.Select(p => p.Sku).ToArray()); sku.SelectedIndex = 0;
        var qty = new NumericUpDown { Location = new Point(20, 192), Width = 315, Minimum = 1, Maximum = 10000, Value = 10 };
        d.Controls.AddRange([
            new Label { Text = "Tedarikçi", Location = new Point(20, 16), AutoSize = true }, sup,
            new Label { Text = "Hedef Depo", Location = new Point(20, 69), AutoSize = true }, wh,
            new Label { Text = "SKU", Location = new Point(20, 122), AutoSize = true }, sku,
            new Label { Text = "Sipariş Adedi", Location = new Point(20, 173), AutoSize = true }, qty
        ]);
        var ok = PrimaryButton("Emir Oluştur");
        ok.Location = new Point(195, 224);
        ok.Click += (_, _) =>
        {
            var prod = products.First(p => p.Sku == sku.Text);
            try { _erp.CreatePurchaseOrder(sup.Text, wh.Text, [(prod.Sku, (int)qty.Value, prod.CostPrice, prod.VatRate)]); d.Close(); ShowPage("Purchasing"); }
            catch (Exception ex) { MessageBox.Show(d, ex.Message, "İşlem Hatası", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        d.Controls.Add(ok);
        d.ShowDialog(this);
    }

    private void ExportMovementsCsv()
    {
        using var sfd = new SaveFileDialog { Filter = "CSV|*.csv", FileName = "meridian-stok-hareketleri.csv" };
        if (sfd.ShowDialog(this) != DialogResult.OK) return;
        var sb = new StringBuilder();
        sb.AppendLine("Tarih,Depo,SKU,Tip,StokDelta,RezerveDelta,Belge,Not");
        foreach (var m in _erp.GetStockMovements(limit: 1000))
        {
            sb.AppendLine($"{m.CreatedAtUtc:O},{m.WarehouseCode},{m.Sku},{TurkishLabels.Movement(m.Type)},{m.QuantityDelta},{m.ReservedDelta},{m.ReferenceNo},\"{m.Note.Replace("\"", "\"\"")}\"");
        }
        File.WriteAllText(sfd.FileName, sb.ToString(), Encoding.UTF8);
    }

    private Panel Card(int width, int height) => new()
    {
        Width = width,
        Height = height,
        BackColor = Color.White,
        Margin = new Padding(0, 0, 14, 14),
        Padding = new Padding(16),
        BorderStyle = BorderStyle.FixedSingle
    };

    private void AddMetric(FlowLayoutPanel row, string title, string value, string sub, string icon)
    {
        var p = Card(232, 108);
        p.Controls.Add(LabelText(title, 8, true, Muted));
        p.Controls.Add(new Label { Text = icon, ForeColor = Blue, Font = new Font("Segoe UI", 14, FontStyle.Bold), AutoSize = true, Location = new Point(192, 12) });
        var v = LabelText(value, 20, true);
        v.Location = new Point(15, 34);
        p.Controls.Add(v);
        var s = LabelText(sub, 8.5f, false, Muted);
        s.Location = new Point(15, 76);
        p.Controls.Add(s);
        row.Controls.Add(p);
    }

    private Button NavButton(string text) => new()
    {
        Text = text,
        Width = 200,
        Height = 42,
        FlatStyle = FlatStyle.Flat,
        FlatAppearance = { BorderSize = 0 },
        BackColor = Color.White,
        ForeColor = Muted,
        TextAlign = ContentAlignment.MiddleLeft,
        Font = new Font("Segoe UI", 9.8f),
        Cursor = Cursors.Hand,
        Padding = new Padding(10, 0, 0, 0),
        UseMnemonic = false
    };

    private static Label LabelText(string text, float size = 10, bool bold = false, Color? color = null) => new()
    {
        Text = text,
        AutoSize = true,
        Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular),
        ForeColor = color ?? Ink,
        UseMnemonic = false
    };

    private static DataGridView MakeGrid(Control parent, string[] headers, int[] widths)
    {
        var g = new DataGridView
        {
            AllowUserToAddRows = false,
            AllowUserToResizeRows = false,
            RowHeadersVisible = false,
            ReadOnly = true,
            BackgroundColor = Color.White,
            BorderStyle = BorderStyle.None,
            GridColor = Line,
            EnableHeadersVisualStyles = false,
            ColumnHeadersHeight = 36,
            RowTemplate = { Height = 36 },
            Font = new Font("Segoe UI", 9),
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            MultiSelect = false
        };
        for (int i = 0; i < headers.Length; i++)
        {
            g.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = headers[i], Width = widths[i] });
        }
        g.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Color.FromArgb(249, 250, 252),
            ForeColor = Muted,
            Font = new Font("Segoe UI", 8, FontStyle.Bold)
        };
        g.DefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Color.White,
            ForeColor = Ink,
            SelectionBackColor = Color.FromArgb(237, 242, 252),
            SelectionForeColor = Ink
        };
        parent.Controls.Add(g);
        return g;
    }

    private static Button PrimaryButton(string text)
    {
        var b = new Button
        {
            Text = text,
            Size = new Size(140, 36),
            BackColor = Blue,
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 9, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        b.FlatAppearance.BorderSize = 0;
        return b;
    }

    private void RefreshLicenseHeader()
    {
        if (_licenseHeaderLabel is null) return;
        var st = _license.GetState();
        if (!st.Allowed)
        {
            _licenseHeaderLabel.ForeColor = Color.FromArgb(220, 38, 38);
            _licenseHeaderLabel.Text = $"⚿ {st.StatusText} | HWID: {st.DeviceHwid.Hwid}";
        }
        else if (st.HasLicenseFile)
        {
            _licenseHeaderLabel.ForeColor = Color.FromArgb(22, 163, 74);
            _licenseHeaderLabel.Text = $"✓ TPM 2.0 Lisans: {st.CustomerName} ({st.DeviceTpm.BackingMode})";
        }
        else
        {
            _licenseHeaderLabel.ForeColor = Color.FromArgb(180, 100, 10);
            _licenseHeaderLabel.Text = $"⚿ Deneme Modu | {st.DeviceTpm.BackingMode} | {st.DeviceHwid.Hwid}";
        }
    }

    private void BuildLicenseLockedBanner(FlowLayoutPanel wrap, string reason)
    {
        var card = Card(976, 190);
        card.Controls.Add(LabelText("Bu modül donanım lisansı tarafından engellendi", 13, true, Color.FromArgb(220, 38, 38)));
        var lbl = new Label
        {
            Text = reason,
            Location = new Point(16, 48),
            Size = new Size(920, 56),
            ForeColor = Ink,
            Font = new Font("Segoe UI", 10f)
        };
        card.Controls.Add(lbl);
        var go = PrimaryButton("Lisans & TPM 2.0 Ekranını Aç");
        go.Width = 230;
        go.Location = new Point(16, 118);
        go.Click += (_, _) => ShowPage("Licensing");
        card.Controls.Add(go);
        wrap.Controls.Add(card);
    }

    private void BuildLicensing(FlowLayoutPanel wrap)
    {
        var st = _license.GetState();

        var infoCard = Card(976, 300);
        infoCard.Controls.Add(LabelText("Donanım Kimliği ve Mühürlü AES-256-GCM Zarf Özeti", 11.5f, true));

        var details = new Label
        {
            Location = new Point(16, 48),
            Size = new Size(940, 232),
            Font = new Font("Consolas", 9.5f),
            ForeColor = Ink,
            UseMnemonic = false,
            Text = string.Join(Environment.NewLine, new[]
            {
                $"Durum               : {st.StatusText} ({st.Message})",
                $"Makine / Platform   : {st.DeviceHwid.MachineName} ({st.DeviceHwid.Platform})",
                $"HWID                : {st.DeviceHwid.Hwid}",
                $"  MachineGuid/SMBIOS: {st.DeviceHwid.MachineGuidHash} / {st.DeviceHwid.FirmwareUuidHash}",
                $"TPM 2.0 Sağlayıcı   : {st.DeviceTpm.BackingMode} (Donanım={st.DeviceTpm.IsHardwareTpm})",
                $"TPM Parmak İzi      : {st.DeviceTpm.Thumbprint}",
                $"Lisans Anahtarı     : {st.LicenseKey ?? "-"}",
                $"Müşteri / VKN       : {(st.CustomerName is null ? "-" : $"{st.CustomerName} (VKN: {st.TaxIdVkn})")}",
                $"Kota & Modüller     : {(st.MaxUsers is null ? "-" : $"{st.MaxUsers} kullanıcı / {st.MaxWarehouses} depo | {string.Join(", ", st.AllowedModules)}")}",
                $"Bitiş / Son Kontrol : {(st.ExpiresAtUtc is null ? "-" : $"{st.ExpiresAtUtc:yyyy-MM-dd HH:mm} UTC (Son heartbeat: {st.LastVerifiedUtc:yyyy-MM-dd HH:mm} UTC)")}"
            })
        };
        infoCard.Controls.Add(details);
        wrap.Controls.Add(infoCard);

        var actCard = Card(976, 200);
        actCard.Controls.Add(LabelText("Meridian Auth Üzerinden TPM 2.0 Aktivasyonu ve Canlı Heartbeat", 11.5f, true));

        var lblUrl = LabelText("Meridian Auth URL", 8.5f, true, Muted);
        lblUrl.Location = new Point(16, 48);
        actCard.Controls.Add(lblUrl);
        var txtUrl = new TextBox { Text = _license.AuthServerUrl, Location = new Point(16, 68), Width = 280 };
        actCard.Controls.Add(txtUrl);

        var lblKey = LabelText("Lisans Anahtarı (MRD-...)", 8.5f, true, Muted);
        lblKey.Location = new Point(314, 48);
        actCard.Controls.Add(lblKey);
        var txtKey = new TextBox { Text = st.LicenseKey ?? "", Location = new Point(314, 68), Width = 280 };
        actCard.Controls.Add(txtKey);

        var btnActivate = PrimaryButton("TPM 2.0 ile Aktive Et");
        btnActivate.Width = 175;
        btnActivate.Location = new Point(612, 62);
        actCard.Controls.Add(btnActivate);

        var btnHeartbeat = SmallButton("Canlı Heartbeat");
        btnHeartbeat.Width = 140;
        btnHeartbeat.Height = 36;
        btnHeartbeat.Location = new Point(798, 62);
        actCard.Controls.Add(btnHeartbeat);

        var msgLabel = new Label
        {
            Location = new Point(16, 118),
            Size = new Size(940, 62),
            ForeColor = Muted,
            Font = new Font("Segoe UI", 9.5f),
            Text = $"Lisans dosyası yolu: {_license.LicenseFilePath ?? ErpLicenseGuard.DefaultLicenseFile}"
        };
        actCard.Controls.Add(msgLabel);

        btnActivate.Click += async (_, _) =>
        {
            btnActivate.Enabled = false;
            msgLabel.ForeColor = Muted;
            msgLabel.Text = "TPM 2.0 challenge imzalanıyor ve AES-256-GCM zarfı açılıyor...";
            try
            {
                await _license.ActivateAsync(txtUrl.Text, txtKey.Text);
                ShowPage("Licensing");
            }
            catch (Exception ex)
            {
                msgLabel.ForeColor = Color.FromArgb(220, 38, 38);
                msgLabel.Text = ex.Message;
            }
            finally
            {
                btnActivate.Enabled = true;
            }
        };

        btnHeartbeat.Click += async (_, _) =>
        {
            btnHeartbeat.Enabled = false;
            try
            {
                var verified = await _license.VerifyHeartbeatAsync(txtUrl.Text);
                RefreshLicenseHeader();
                ShowPage("Licensing");
                if (!verified.Allowed)
                {
                    MessageBox.Show(this, verified.Message, "Kill-Switch Engeli", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            catch (Exception ex)
            {
                msgLabel.ForeColor = Color.FromArgb(220, 38, 38);
                msgLabel.Text = ex.Message;
            }
            finally
            {
                btnHeartbeat.Enabled = true;
            }
        };

        wrap.Controls.Add(actCard);
    }

    private static Button SmallButton(string text) => new()
    {
        Text = text,
        Size = new Size(100, 32),
        FlatStyle = FlatStyle.Flat,
        BackColor = Color.White,
        ForeColor = Blue,
        Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
        Cursor = Cursors.Hand
    };
}
