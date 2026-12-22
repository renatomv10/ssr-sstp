using System.Drawing;
using System.Text;
using System.Text.Json;
using SsrEmulator.Core;
using SsrEmulator.Models;

namespace SsrEmulator.UI;

public sealed class MainForm : Form
{
    // Paleta limpa do Windows nativo (clássico moderno: Win7 / Win10 / Win11 WinForms)
    private static readonly Color WinBg = SystemColors.Control;
    private static readonly Color WinHeaderBg = Color.White;
    private static readonly Color WinHeaderAccent = Color.FromArgb(0, 90, 158);
    private static readonly Color WinClassicLcdBg = Color.FromArgb(190, 212, 168);
    private static readonly Color WinClassicLcdFg = Color.FromArgb(22, 42, 20);
    private static readonly Font UiFont = new("Segoe UI", 9f, FontStyle.Regular);
    private static readonly Font UiBold = new("Segoe UI", 9f, FontStyle.Bold);
    private static readonly Font MonoFont = new("Consolas", 9f, FontStyle.Regular);
    private static readonly Font LcdFont = new("Consolas", 15f, FontStyle.Bold);

    private readonly SsrStore _store;
    private readonly ModemGateway _gateway;
    private readonly ProtocolEngine _engine;
    private readonly Tip200Simulator _simulator;

    // Status bar
    private readonly ToolStripStatusLabel _stModem = new("DESCONECTADO");
    private readonly ToolStripStatusLabel _stMode = new("Motor: Sniffer Passivo");
    private readonly ToolStripStatusLabel _stCd = new("CD");
    private readonly ToolStripStatusLabel _stRi = new("RI");
    private readonly ToolStripStatusLabel _stDsr = new("DSR");
    private readonly ToolStripStatusLabel _stCts = new("CTS");
    private readonly ToolStripStatusLabel _stSession = new("Sessão: nenhuma");
    private readonly ToolStripStatusLabel _stClock = new("");
    private readonly ComboBox _cboGlobalMode = new();

    // Aba 1: Modem & Sniffer
    private readonly ComboBox _cboPort = new();
    private readonly ComboBox _cboPreset = new();
    private readonly ComboBox _cboBaud = new();
    private readonly ComboBox _cboFraming = new();
    private readonly Label _lblPresetDesc = new();
    private readonly CheckBox _chkAutoAnswer = new();
    private readonly NumericUpDown _numRings = new();
    private readonly TextBox _txtDialNumber = new();
    private readonly TextBox _txtAtLog = new();
    private readonly TextBox _txtAtCmd = new();
    private readonly ListView _lvSniffer = new();
    private readonly ComboBox _cboTxFormat = new();
    private readonly TextBox _txtTxPayload = new();
    private readonly TextBox _txtAnalyzeIn = new();
    private readonly TextBox _txtAnalyzeOut = new();
    private readonly ListView _lvRules = new();
    private readonly TextBox _txtRuleName = new();
    private readonly ComboBox _cboRuleType = new();
    private readonly TextBox _txtRuleMatch = new();
    private readonly TextBox _txtRuleReply = new();
    private readonly NumericUpDown _numRuleDelay = new();

    // Aba 2: Terminais & Técnicos
    private readonly ListView _lvTerminals = new();
    private readonly TextBox _txtTermNum = new();
    private readonly TextBox _txtTermSerial = new();
    private readonly TextBox _txtTermCnl = new();
    private readonly ComboBox _cboTermBilling = new();
    private readonly ComboBox _cboTermDisplay = new();
    private readonly TextBox _txtTermMedia = new();
    private readonly TextBox _txtTermF1 = new();
    private readonly TextBox _txtTermF2 = new();
    private readonly TextBox _txtTermF3 = new();
    private readonly ListView _lvTechs = new();
    private readonly TextBox _txtTechCode = new();
    private readonly TextBox _txtTechPass = new();
    private readonly TextBox _txtTechName = new();
    private readonly TextBox _txtCfgSstp = new();
    private readonly CheckBox _chkValTech = new();
    private readonly CheckBox _chkValTerm = new();
    private readonly CheckBox _chkValEprom = new();
    private readonly CheckBox _chkValSeq = new();
    private readonly CheckBox _chkAllowReinstall = new();

    // Aba 3: Tarifação, Bilhetes & Sessões
    private readonly TextBox _txtTariffName = new();
    private readonly TextBox _txtTariffVer = new();
    private readonly TextBox _txtTariffUnit = new();
    private readonly TextBox _txtTariffFree = new();
    private readonly TextBox _txtTariffCadences = new();
    private readonly ListView _lvRecords = new();
    private readonly ListView _lvSessions = new();
    private readonly TextBox _txtSessionInspect = new();

    // Aba 4: Simulador TIP-200
    private readonly Label _lblLcd1 = new();
    private readonly Label _lblLcd2 = new();
    private readonly Label _lblSimStatus = new();
    private readonly Label _lblSimClock = new();
    private readonly TextBox _txtSimTerm = new();
    private readonly TextBox _txtSimSstp = new();
    private readonly TextBox _txtSimTech = new();
    private readonly TextBox _txtSimSerial = new();
    private readonly TextBox _txtSimEprom = new();

    private readonly System.Windows.Forms.Timer _clockTimer = new();
    private bool _suppressRuleCheck;

    public MainForm()
    {
        _store = new SsrStore();
        _gateway = new ModemGateway();
        _engine = new ProtocolEngine(_store, _gateway.SendRawBytes);
        _simulator = new Tip200Simulator(_gateway);

        _gateway.StatusChanged += st => RunOnUi(() => UpdateModemStatusUi(st));
        _gateway.AtLog += (dir, txt) => RunOnUi(() => AppendAtLog(dir, txt));
        _gateway.SessionOpened += _engine.OnSessionOpen;
        _gateway.SessionClosed += _engine.OnSessionClose;
        _gateway.DataReceived += _engine.OnDataRx;

        _engine.CaptureEventLogged += ev => RunOnUi(() => AppendSnifferRow(ev));
        _engine.DataChanged += () => RunOnUi(RefreshDataViews);
        _simulator.StateChanged += st => RunOnUi(() => UpdateSimulatorUi(st));

        InitializeWindow();
        LoadInitialData();

        _clockTimer.Interval = 1000;
        _clockTimer.Tick += (_, _) => _stClock.Text = DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss");
        _clockTimer.Start();
    }

    private void RunOnUi(Action action)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(action); } catch { }
        }
        else action();
    }

    private void InitializeWindow()
    {
        Text = "SSR / SSTP — Sistema de Supervisão Remota (Daruma TIP-200 / TPCI)";
        Size = new Size(1280, 820);
        MinimumSize = new Size(1100, 700);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = WinBg;
        Font = UiFont;

        // 1. Menu padrão Windows
        var menu = BuildMenuStrip();

        // 2. Cabeçalho limpo estilo desktop Windows nativo
        var headerPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 48,
            BackColor = WinHeaderBg,
            Padding = new Padding(12, 8, 12, 8),
        };
        headerPanel.Paint += (_, e) =>
        {
            using var pen = new Pen(Color.FromArgb(210, 215, 222));
            e.Graphics.DrawLine(pen, 0, headerPanel.Height - 1, headerPanel.Width, headerPanel.Height - 1);
        };

        var lblTitle = new Label
        {
            Text = "Sistema de Supervisão Remota (SSR / SSTP) — Daruma TIP-200",
            ForeColor = WinHeaderAccent,
            Font = new Font("Segoe UI", 11f, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(12, 13),
        };

        var lblMode = new Label
        {
            Text = "Motor SSR:",
            ForeColor = Color.FromArgb(60, 68, 78),
            Font = UiBold,
            AutoSize = true,
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
            Location = new Point(headerPanel.Width - 340, 15),
        };

        _cboGlobalMode.DropDownStyle = ComboBoxStyle.DropDownList;
        _cboGlobalMode.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _cboGlobalMode.Width = 250;
        _cboGlobalMode.Location = new Point(headerPanel.Width - 262, 12);
        _cboGlobalMode.Items.AddRange(new object[]
        {
            "Sniffer Passivo (Eng. Reversa)",
            "Auto-Resposta (Regras)",
            "Emulador SSR (Referência)",
        });
        _cboGlobalMode.SelectedIndexChanged += (_, _) => OnGlobalModeChanged();

        headerPanel.Controls.Add(lblTitle);
        headerPanel.Controls.Add(lblMode);
        headerPanel.Controls.Add(_cboGlobalMode);

        // 3. Abas principais
        var tabs = new TabControl
        {
            Dock = DockStyle.Fill,
            Padding = new Point(12, 5),
        };
        tabs.TabPages.Add(BuildTabModemSniffer());
        tabs.TabPages.Add(BuildTabTerminals());
        tabs.TabPages.Add(BuildTabTariffsAndSessions());
        tabs.TabPages.Add(BuildTabSimulator());
        tabs.TabPages.Add(BuildTabBenchGuide());

        // 4. Barra de status padrão Windows
        var status = BuildStatusStrip();

        Controls.Add(tabs);
        Controls.Add(headerPanel);
        Controls.Add(menu);
        Controls.Add(status);
        MainMenuStrip = menu;
    }

    private MenuStrip BuildMenuStrip()
    {
        var menu = new MenuStrip
        {
            RenderMode = ToolStripRenderMode.ManagerRenderMode,
        };

        var mArquivo = new ToolStripMenuItem("&Arquivo");
        mArquivo.DropDownItems.Add("Exportar Sessão Atual (JSON)...", null, (_, _) => ExportActiveSession());
        mArquivo.DropDownItems.Add(new ToolStripSeparator());
        mArquivo.DropDownItems.Add("&Sair", null, (_, _) => Close());

        var mModem = new ToolStripMenuItem("&Modem");
        mModem.DropDownItems.Add("Atualizar Portas COM", null, (_, _) => RefreshPorts());
        mModem.DropDownItems.Add("Ativar Modo Virtual (Sem Modem)", null, (_, _) => ActivateVirtualMode(false));
        mModem.DropDownItems.Add("Ativar Virtual + Emulador SSR (Demo)", null, (_, _) => ActivateVirtualMode(true));
        mModem.DropDownItems.Add(new ToolStripSeparator());
        mModem.DropDownItems.Add("Atender Chamada (ATA)", null, (_, _) => SafeAction(() => _gateway.AnswerCall()));
        mModem.DropDownItems.Add("Desligar Chamada (ATH)", null, (_, _) => SafeAction(() => _gateway.Hangup()));
        mModem.DropDownItems.Add("Desconectar Porta", null, (_, _) => _gateway.Disconnect());

        var mAjuda = new ToolStripMenuItem("A&juda");
        mAjuda.DropDownItems.Add("Sobre o Emulador SSR...", null, (_, _) =>
            MessageBox.Show(
                "Emulador de Sistema de Supervisão Remota (SSR / SSTP)\n" +
                "Versão Desktop C# (.NET 8 WinForms — Visual Windows Nativo)\n\n" +
                "Baseado no Manual Técnico Daruma TIP-200 (DMT 289-002)\n" +
                "e arquitetura CPqD Supervisão Remota (1200 bps).",
                "Sobre",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information));

        menu.Items.AddRange(new ToolStripItem[] { mArquivo, mModem, mAjuda });
        return menu;
    }

    private StatusStrip BuildStatusStrip()
    {
        var st = new StatusStrip
        {
            RenderMode = ToolStripRenderMode.ManagerRenderMode,
            SizingGrip = true,
        };

        void StylePanel(ToolStripStatusLabel lbl, int width = 0)
        {
            lbl.BorderSides = ToolStripStatusLabelBorderSides.Right;
            lbl.BorderStyle = Border3DStyle.Etched;
            if (width > 0) { lbl.AutoSize = false; lbl.Width = width; }
        }

        StylePanel(_stModem, 260);
        StylePanel(_stMode, 220);
        StylePanel(_stCd, 38);
        StylePanel(_stRi, 38);
        StylePanel(_stDsr, 42);
        StylePanel(_stCts, 42);
        StylePanel(_stSession);
        _stSession.Spring = true;
        _stSession.TextAlign = ContentAlignment.MiddleLeft;
        _stClock.AutoSize = false;
        _stClock.Width = 150;

        st.Items.AddRange(new ToolStripItem[] { _stModem, _stMode, _stCd, _stRi, _stDsr, _stCts, _stSession, _stClock });
        return st;
    }

    private Button MakeClassicButton(string text, int w, int h, EventHandler onClick)
    {
        var b = new Button
        {
            Text = text,
            Size = new Size(w, h),
            UseVisualStyleBackColor = true,
            Font = UiFont,
        };
        b.Click += onClick;
        return b;
    }

    private static ListView MakeClassicListView(params (string Title, int Width)[] cols)
    {
        var lv = new ListView
        {
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.White,
            Font = UiFont,
        };
        foreach (var (t, w) in cols) lv.Columns.Add(t, w);
        return lv;
    }

    // ==================== ABA 1: MODEM & SNIFFER ====================
    private TabPage BuildTabModemSniffer()
    {
        var page = new TabPage("1. Modem & Sniffer") { BackColor = WinBg, Padding = new Padding(6) };

        var mainSplit = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            SplitterDistance = 415,
            BackColor = WinBg,
        };

        // --- ESQUERDA: Controle do Modem + Console AT ---
        var grpModem = new GroupBox
        {
            Text = "Gateway de Modem (Serial COM / Virtual 1200 bps)",
            Dock = DockStyle.Fill,
            Padding = new Padding(8),
        };

        int y = 20;
        grpModem.Controls.Add(new Label { Text = "Porta COM:", Location = new Point(10, y + 3), AutoSize = true });
        _cboPort.DropDownStyle = ComboBoxStyle.DropDownList;
        _cboPort.Location = new Point(88, y);
        _cboPort.Width = 200;
        var btnRefPorts = MakeClassicButton("Atualizar", 85, 23, (_, _) => RefreshPorts());
        btnRefPorts.Location = new Point(296, y - 1);
        grpModem.Controls.AddRange(new Control[] { _cboPort, btnRefPorts });

        y += 30;
        grpModem.Controls.Add(new Label { Text = "Perfil 1200:", Location = new Point(10, y + 3), AutoSize = true });
        _cboPreset.DropDownStyle = ComboBoxStyle.DropDownList;
        _cboPreset.Location = new Point(88, y);
        _cboPreset.Width = 293;
        _cboPreset.SelectedIndexChanged += (_, _) => OnPresetSelected();
        grpModem.Controls.Add(_cboPreset);

        y += 30;
        grpModem.Controls.Add(new Label { Text = "Baud DTE:", Location = new Point(10, y + 3), AutoSize = true });
        _cboBaud.DropDownStyle = ComboBoxStyle.DropDownList;
        _cboBaud.Items.AddRange(new object[] { "1200", "2400", "9600", "19200", "57600", "115200" });
        _cboBaud.SelectedItem = "9600";
        _cboBaud.Location = new Point(88, y);
        _cboBaud.Width = 95;

        grpModem.Controls.Add(new Label { Text = "Enquadr.:", Location = new Point(195, y + 3), AutoSize = true });
        _cboFraming.DropDownStyle = ComboBoxStyle.DropDownList;
        _cboFraming.Items.AddRange(new object[] { "8N1", "7E1", "7O1", "8E1", "8N2" });
        _cboFraming.SelectedIndex = 0;
        _cboFraming.Location = new Point(265, y);
        _cboFraming.Width = 116;
        grpModem.Controls.AddRange(new Control[] { _cboBaud, _cboFraming });

        y += 28;
        _lblPresetDesc.Location = new Point(10, y);
        _lblPresetDesc.Size = new Size(372, 42);
        _lblPresetDesc.BorderStyle = BorderStyle.FixedSingle;
        _lblPresetDesc.BackColor = Color.FromArgb(240, 246, 255);
        _lblPresetDesc.Padding = new Padding(4);
        grpModem.Controls.Add(_lblPresetDesc);

        y += 48;
        _chkAutoAnswer.Text = "Auto-atender (ATA) após";
        _chkAutoAnswer.Checked = true;
        _chkAutoAnswer.AutoSize = true;
        _chkAutoAnswer.Location = new Point(10, y + 2);
        _numRings.Minimum = 1;
        _numRings.Maximum = 10;
        _numRings.Value = 1;
        _numRings.Location = new Point(165, y);
        _numRings.Width = 45;
        grpModem.Controls.Add(new Label { Text = "toque(s)", Location = new Point(216, y + 3), AutoSize = true });
        grpModem.Controls.AddRange(new Control[] { _chkAutoAnswer, _numRings });

        y += 30;
        var btnConnCom = MakeClassicButton("Conectar COM", 120, 26, (_, _) => ConnectSelectedSerial());
        btnConnCom.Location = new Point(10, y);
        btnConnCom.Font = UiBold;
        var btnConnVirt = MakeClassicButton("Modo Virtual", 120, 26, (_, _) => ActivateVirtualMode(false));
        btnConnVirt.Location = new Point(136, y);
        var btnDisconn = MakeClassicButton("Desconectar", 120, 26, (_, _) => _gateway.Disconnect());
        btnDisconn.Location = new Point(262, y);
        grpModem.Controls.AddRange(new Control[] { btnConnCom, btnConnVirt, btnDisconn });

        y += 34;
        var btnAta = MakeClassicButton("Atender (ATA)", 92, 24, (_, _) => SafeAction(() => _gateway.AnswerCall()));
        btnAta.Location = new Point(10, y);
        var btnAth = MakeClassicButton("Desligar (ATH)", 96, 24, (_, _) => SafeAction(() => _gateway.Hangup()));
        btnAth.Location = new Point(106, y);
        _txtDialNumber.Location = new Point(208, y + 1);
        _txtDialNumber.Width = 86;
        _txtDialNumber.PlaceholderText = "Nº TPCI";
        var btnDial = MakeClassicButton("Chamar 07", 84, 24, (_, _) => SafeAction(() => _gateway.DialTpci(_txtDialNumber.Text)));
        btnDial.Location = new Point(298, y);
        grpModem.Controls.AddRange(new Control[] { btnAta, btnAth, _txtDialNumber, btnDial });

        y += 32;
        grpModem.Controls.Add(new Label { Text = "Console AT do Modem:", Location = new Point(10, y), AutoSize = true, Font = UiBold });

        y += 18;
        _txtAtLog.Multiline = true;
        _txtAtLog.ReadOnly = true;
        _txtAtLog.ScrollBars = ScrollBars.Vertical;
        _txtAtLog.BorderStyle = BorderStyle.FixedSingle;
        _txtAtLog.BackColor = Color.White;
        _txtAtLog.Font = MonoFont;
        _txtAtLog.Location = new Point(10, y);
        _txtAtLog.Size = new Size(372, 270);
        _txtAtLog.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        grpModem.Controls.Add(_txtAtLog);

        var pnlAtSend = new Panel { Dock = DockStyle.Bottom, Height = 30 };
        _txtAtCmd.Location = new Point(2, 4);
        _txtAtCmd.Width = 285;
        _txtAtCmd.PlaceholderText = "Comando AT (ex: ATI3, AT+MS?, ATS0?)";
        var btnSendAt = MakeClassicButton("Enviar AT", 82, 23, (_, _) =>
        {
            SafeAction(() =>
            {
                _gateway.SendAtCommand(_txtAtCmd.Text);
                _txtAtCmd.Clear();
            });
        });
        btnSendAt.Location = new Point(292, 3);
        pnlAtSend.Controls.AddRange(new Control[] { _txtAtCmd, btnSendAt });
        grpModem.Controls.Add(pnlAtSend);

        mainSplit.Panel1.Controls.Add(grpModem);

        // --- DIREITA: Sniffer (topo) + Analisador/Regras (base) ---
        var rightSplit = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            SplitterDistance = 365,
            BackColor = WinBg,
        };

        var grpSniffer = new GroupBox
        {
            Text = "Sniffer de Protocolo em Tempo Real (clique em uma linha para inspecionar CRC/Framing)",
            Dock = DockStyle.Fill,
            Padding = new Padding(6),
        };

        var pnlSniffTop = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 30, FlowDirection = FlowDirection.LeftToRight };
        pnlSniffTop.Controls.Add(MakeClassicButton("Exportar JSON...", 112, 23, (_, _) => ExportActiveSession()));
        pnlSniffTop.Controls.Add(MakeClassicButton("Limpar Tela", 88, 23, (_, _) => _lvSniffer.Items.Clear()));
        pnlSniffTop.Controls.Add(new Label { Text = "  Envio rápido:", AutoSize = true, Margin = new Padding(6, 5, 2, 0) });

        foreach (var (lbl, hex, note) in new[]
        {
            ("ENQ 05", "05", "ENQ (0x05)"),
            ("ACK 06", "06", "ACK (0x06)"),
            ("NAK 15", "15", "NAK (0x15)"),
            ("EOT 04", "04", "EOT (0x04)"),
            ("DLE+ACK", "10 06", "DLE+ACK"),
            ("FLAG 7E", "7E", "HDLC Flag"),
        })
        {
            var h = hex; var n = note;
            pnlSniffTop.Controls.Add(MakeClassicButton(lbl, 64, 23, (_, _) => SendManualQuick(h, n)));
        }

        _lvSniffer.View = View.Details;
        _lvSniffer.FullRowSelect = true;
        _lvSniffer.GridLines = true;
        _lvSniffer.BorderStyle = BorderStyle.FixedSingle;
        _lvSniffer.BackColor = Color.White;
        _lvSniffer.Font = MonoFont;
        _lvSniffer.Dock = DockStyle.Fill;
        _lvSniffer.Columns.Add("Hora", 92);
        _lvSniffer.Columns.Add("Dir", 54);
        _lvSniffer.Columns.Add("Tam", 44);
        _lvSniffer.Columns.Add("Hexadecimal", 270);
        _lvSniffer.Columns.Add("ASCII", 150);
        _lvSniffer.Columns.Add("Análise / Notas", 210);
        _lvSniffer.SelectedIndexChanged += (_, _) =>
        {
            if (_lvSniffer.SelectedItems.Count == 0) return;
            var hex = _lvSniffer.SelectedItems[0].SubItems[3].Text;
            if (!string.IsNullOrWhiteSpace(hex))
            {
                _txtAnalyzeIn.Text = hex;
                RunAnalyzer();
            }
        };

        var pnlTx = new Panel { Dock = DockStyle.Bottom, Height = 30 };
        _cboTxFormat.DropDownStyle = ComboBoxStyle.DropDownList;
        _cboTxFormat.Items.AddRange(new object[] { "HEX", "ASCII" });
        _cboTxFormat.SelectedIndex = 0;
        _cboTxFormat.Location = new Point(2, 4);
        _cboTxFormat.Width = 70;
        _txtTxPayload.Location = new Point(78, 4);
        _txtTxPayload.Width = 540;
        _txtTxPayload.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _txtTxPayload.Font = MonoFont;
        _txtTxPayload.PlaceholderText = "Bytes HEX (ex: 02 30 30 03 55) ou texto ASCII";
        var btnTx = MakeClassicButton("Transmitir (TX)", 110, 23, (_, _) => SendManualFromBar());
        btnTx.Location = new Point(624, 3);
        btnTx.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnTx.Font = UiBold;
        pnlTx.Controls.AddRange(new Control[] { _cboTxFormat, _txtTxPayload, btnTx });

        grpSniffer.Controls.Add(_lvSniffer);
        grpSniffer.Controls.Add(pnlSniffTop);
        grpSniffer.Controls.Add(pnlTx);
        rightSplit.Panel1.Controls.Add(grpSniffer);

        // Sub-abas inferiores: Analisador CRC + Regras Auto-Resposta
        var subTabs = new TabControl { Dock = DockStyle.Fill };

        // Sub-aba Analisador
        var tpAnalyze = new TabPage("Analisador de Frames, CRC & Paridade") { BackColor = WinBg, Padding = new Padding(6) };
        var pnlAnTop = new Panel { Dock = DockStyle.Top, Height = 32 };
        _txtAnalyzeIn.Location = new Point(0, 4);
        _txtAnalyzeIn.Width = 620;
        _txtAnalyzeIn.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _txtAnalyzeIn.Font = MonoFont;
        _txtAnalyzeIn.PlaceholderText = "Cole bytes em HEX (ex: 02 48 45 4C 4C 4F 03 ...) ou clique numa linha RX acima";
        var btnAn = MakeClassicButton("Analisar Bytes", 110, 23, (_, _) => RunAnalyzer());
        btnAn.Location = new Point(628, 3);
        btnAn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnAn.Font = UiBold;
        pnlAnTop.Controls.AddRange(new Control[] { _txtAnalyzeIn, btnAn });

        _txtAnalyzeOut.Multiline = true;
        _txtAnalyzeOut.ReadOnly = true;
        _txtAnalyzeOut.ScrollBars = ScrollBars.Vertical;
        _txtAnalyzeOut.BorderStyle = BorderStyle.FixedSingle;
        _txtAnalyzeOut.BackColor = Color.White;
        _txtAnalyzeOut.Font = MonoFont;
        _txtAnalyzeOut.Dock = DockStyle.Fill;
        _txtAnalyzeOut.Text = "Nenhum frame analisado ainda. Clique em um pacote RX no Sniffer ou digite bytes HEX acima.";

        tpAnalyze.Controls.Add(_txtAnalyzeOut);
        tpAnalyze.Controls.Add(pnlAnTop);

        // Sub-aba Regras Auto-Resposta
        var tpRules = new TabPage("Regras de Auto-Resposta (Eng. Reversa)") { BackColor = WinBg, Padding = new Padding(6) };
        _lvRules.View = View.Details;
        _lvRules.CheckBoxes = true;
        _lvRules.FullRowSelect = true;
        _lvRules.GridLines = true;
        _lvRules.BorderStyle = BorderStyle.FixedSingle;
        _lvRules.BackColor = Color.White;
        _lvRules.Dock = DockStyle.Fill;
        _lvRules.Columns.Add("Ativa / Nome", 210);
        _lvRules.Columns.Add("Condição", 120);
        _lvRules.Columns.Add("Valor", 110);
        _lvRules.Columns.Add("Responder HEX", 130);
        _lvRules.Columns.Add("Atraso", 65);
        _lvRules.ItemChecked += (_, e) =>
        {
            if (_suppressRuleCheck) return;
            if (e.Item.Tag is int id) _store.ToggleRule(id, e.Item.Checked);
        };

        var pnlRuleForm = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 34, Padding = new Padding(0, 4, 0, 0) };
        _txtRuleName.Width = 140; _txtRuleName.PlaceholderText = "Nome da regra";
        _cboRuleType.DropDownStyle = ComboBoxStyle.DropDownList;
        _cboRuleType.Width = 125;
        _cboRuleType.Items.AddRange(new object[] { "contains_hex", "starts_with_hex", "on_connect", "on_idle_ms" });
        _cboRuleType.SelectedIndex = 0;
        _txtRuleMatch.Width = 85; _txtRuleMatch.PlaceholderText = "HEX ou ms";
        _txtRuleReply.Width = 100; _txtRuleReply.PlaceholderText = "TX HEX (ex:06)";
        _numRuleDelay.Width = 55; _numRuleDelay.Maximum = 5000; _numRuleDelay.Value = 60;
        var btnAddRule = MakeClassicButton("Adicionar", 78, 23, (_, _) =>
        {
            _store.AddRule(new AutoReplyRule
            {
                Name = string.IsNullOrWhiteSpace(_txtRuleName.Text) ? "Nova Regra" : _txtRuleName.Text.Trim(),
                Enabled = true,
                MatchType = _cboRuleType.SelectedItem?.ToString() ?? "contains_hex",
                MatchValue = _txtRuleMatch.Text.Trim(),
                ReplyHex = _txtRuleReply.Text.Trim(),
                DelayMs = (int)_numRuleDelay.Value,
            });
            _txtRuleName.Clear(); _txtRuleMatch.Clear(); _txtRuleReply.Clear();
            RefreshRules();
        });
        var btnDelRule = MakeClassicButton("Remover Sel.", 86, 23, (_, _) =>
        {
            if (_lvRules.SelectedItems.Count > 0 && _lvRules.SelectedItems[0].Tag is int id)
            {
                _store.DeleteRule(id);
                RefreshRules();
            }
        });
        pnlRuleForm.Controls.AddRange(new Control[] { _txtRuleName, _cboRuleType, _txtRuleMatch, _txtRuleReply, _numRuleDelay, btnAddRule, btnDelRule });

        tpRules.Controls.Add(_lvRules);
        tpRules.Controls.Add(pnlRuleForm);

        subTabs.TabPages.Add(tpAnalyze);
        subTabs.TabPages.Add(tpRules);
        rightSplit.Panel2.Controls.Add(subTabs);

        mainSplit.Panel2.Controls.Add(rightSplit);
        page.Controls.Add(mainSplit);
        return page;
    }

    // ==================== ABA 2: TERMINAIS & TÉCNICOS ====================
    private TabPage BuildTabTerminals()
    {
        var page = new TabPage("2. Terminais TPCI & Técnicos") { BackColor = WinBg, Padding = new Padding(6) };
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterDistance = 760, BackColor = WinBg };

        // Esquerda: Terminais TPCI
        var grpTerms = new GroupBox { Text = "Terminais TPCI Cadastrados no SSR", Dock = DockStyle.Fill, Padding = new Padding(8) };
        _lvTerminals.View = View.Details;
        _lvTerminals.FullRowSelect = true;
        _lvTerminals.GridLines = true;
        _lvTerminals.BorderStyle = BorderStyle.FixedSingle;
        _lvTerminals.BackColor = Color.White;
        _lvTerminals.Dock = DockStyle.Fill;
        _lvTerminals.Columns.Add("Terminal TPCI", 100);
        _lvTerminals.Columns.Add("Nº Série", 115);
        _lvTerminals.Columns.Add("Status", 100);
        _lvTerminals.Columns.Add("Tarifação", 95);
        _lvTerminals.Columns.Add("Mídia (Display)", 125);
        _lvTerminals.Columns.Add("Seq", 42);
        _lvTerminals.Columns.Add("Última Comunicação", 150);

        var pnlTermActions = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 30 };
        pnlTermActions.Controls.Add(MakeClassicButton("Colocar Pendente", 120, 23, (_, _) =>
        {
            if (_lvTerminals.SelectedItems.Count == 0) return;
            int id = (int)_lvTerminals.SelectedItems[0].Tag!;
            _store.UpdateTerminal(id, t => t.Status = "pendente");
            RefreshTerminals();
        }));
        pnlTermActions.Controls.Add(MakeClassicButton("Chamar TPCI (Tipo 07)", 140, 23, (_, _) =>
        {
            if (_lvTerminals.SelectedItems.Count == 0) return;
            var num = _lvTerminals.SelectedItems[0].Text;
            SafeAction(() => _gateway.DialTpci(num));
        }));
        pnlTermActions.Controls.Add(MakeClassicButton("Remover Terminal", 120, 23, (_, _) =>
        {
            if (_lvTerminals.SelectedItems.Count == 0) return;
            int id = (int)_lvTerminals.SelectedItems[0].Tag!;
            _store.DeleteTerminal(id);
            RefreshTerminals();
        }));

        var grpNewTerm = new GroupBox { Text = "Cadastrar Novo Terminal TPCI", Dock = DockStyle.Bottom, Height = 105, Padding = new Padding(8) };
        _txtTermNum.Location = new Point(10, 22); _txtTermNum.Width = 100; _txtTermNum.PlaceholderText = "Linha (ex:102)";
        _txtTermSerial.Location = new Point(116, 22); _txtTermSerial.Width = 120; _txtTermSerial.Text = "TIP200-0002";
        _txtTermCnl.Location = new Point(242, 22); _txtTermCnl.Width = 75; _txtTermCnl.Text = "11000";
        _cboTermBilling.DropDownStyle = ComboBoxStyle.DropDownList;
        _cboTermBilling.Items.AddRange(new object[] { "autotarifado", "teletarifado" });
        _cboTermBilling.SelectedIndex = 0;
        _cboTermBilling.Location = new Point(323, 22); _cboTermBilling.Width = 110;
        _cboTermDisplay.DropDownStyle = ComboBoxStyle.DropDownList;
        _cboTermDisplay.Items.AddRange(new object[] { "unidades", "moeda" });
        _cboTermDisplay.SelectedIndex = 0;
        _cboTermDisplay.Location = new Point(439, 22); _cboTermDisplay.Width = 90;
        _txtTermMedia.Location = new Point(535, 22); _txtTermMedia.Width = 165; _txtTermMedia.MaxLength = 16; _txtTermMedia.Text = "TIP-200 BANCADA";

        _txtTermF1.Location = new Point(10, 56); _txtTermF1.Width = 65; _txtTermF1.Text = "190";
        _txtTermF2.Location = new Point(82, 56); _txtTermF2.Width = 65; _txtTermF2.Text = "192";
        _txtTermF3.Location = new Point(154, 56); _txtTermF3.Width = 65; _txtTermF3.Text = "193";
        var btnAddTerm = MakeClassicButton("Cadastrar Terminal", 140, 25, (_, _) =>
        {
            SafeAction(() =>
            {
                if (string.IsNullOrWhiteSpace(_txtTermNum.Text))
                    throw new ArgumentException("Informe o número da linha TPCI.");
                _store.AddTerminal(new TerminalTpci
                {
                    TerminalNumber = _txtTermNum.Text.Trim(),
                    SerialNumber = _txtTermSerial.Text.Trim(),
                    Cnl = _txtTermCnl.Text.Trim(),
                    BillingMode = _cboTermBilling.SelectedItem?.ToString() ?? "autotarifado",
                    DisplayMode = _cboTermDisplay.SelectedItem?.ToString() ?? "unidades",
                    MediaMessage = _txtTermMedia.Text.Trim(),
                    F1Number = _txtTermF1.Text.Trim(),
                    F2Number = _txtTermF2.Text.Trim(),
                    F3Number = _txtTermF3.Text.Trim(),
                });
                _txtTermNum.Clear();
                RefreshTerminals();
            });
        });
        btnAddTerm.Location = new Point(235, 55);
        btnAddTerm.Font = UiBold;

        grpNewTerm.Controls.AddRange(new Control[]
        {
            _txtTermNum, _txtTermSerial, _txtTermCnl, _cboTermBilling, _cboTermDisplay, _txtTermMedia,
            _txtTermF1, _txtTermF2, _txtTermF3, btnAddTerm,
        });

        grpTerms.Controls.Add(_lvTerminals);
        grpTerms.Controls.Add(pnlTermActions);
        grpTerms.Controls.Add(grpNewTerm);
        split.Panel1.Controls.Add(grpTerms);

        // Direita: Técnicos + Políticas SSR
        var rightStack = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 310, BackColor = WinBg };

        var grpTech = new GroupBox { Text = "Técnicos Autorizados (6 dígitos cód. + 4 dígitos senha)", Dock = DockStyle.Fill, Padding = new Padding(8) };
        _lvTechs.View = View.Details;
        _lvTechs.FullRowSelect = true;
        _lvTechs.GridLines = true;
        _lvTechs.BorderStyle = BorderStyle.FixedSingle;
        _lvTechs.BackColor = Color.White;
        _lvTechs.Dock = DockStyle.Fill;
        _lvTechs.Columns.Add("Registro (10 dig)", 115);
        _lvTechs.Columns.Add("Nome", 180);

        var pnlTechAdd = new Panel { Dock = DockStyle.Bottom, Height = 64 };
        _txtTechCode.Location = new Point(0, 6); _txtTechCode.Width = 85; _txtTechCode.MaxLength = 6; _txtTechCode.PlaceholderText = "Cód (6)";
        _txtTechPass.Location = new Point(90, 6); _txtTechPass.Width = 65; _txtTechPass.MaxLength = 4; _txtTechPass.PlaceholderText = "Sen (4)";
        _txtTechName.Location = new Point(160, 6); _txtTechName.Width = 175; _txtTechName.PlaceholderText = "Nome do técnico";
        var btnAddTech = MakeClassicButton("Adicionar Técnico", 125, 24, (_, _) =>
        {
            SafeAction(() =>
            {
                _store.AddTechnician(_txtTechCode.Text, _txtTechPass.Text, _txtTechName.Text);
                _txtTechCode.Clear(); _txtTechPass.Clear(); _txtTechName.Clear();
                RefreshTechnicians();
            });
        });
        btnAddTech.Location = new Point(0, 34);
        var btnDelTech = MakeClassicButton("Remover Sel.", 100, 24, (_, _) =>
        {
            if (_lvTechs.SelectedItems.Count > 0 && _lvTechs.SelectedItems[0].Tag is int id)
            {
                _store.DeleteTechnician(id);
                RefreshTechnicians();
            }
        });
        btnDelTech.Location = new Point(132, 34);
        pnlTechAdd.Controls.AddRange(new Control[] { _txtTechCode, _txtTechPass, _txtTechName, btnAddTech, btnDelTech });

        grpTech.Controls.Add(_lvTechs);
        grpTech.Controls.Add(pnlTechAdd);
        rightStack.Panel1.Controls.Add(grpTech);

        var grpCfg = new GroupBox { Text = "Políticas de Validação do SSR", Dock = DockStyle.Fill, Padding = new Padding(10) };
        int cy = 22;
        grpCfg.Controls.Add(new Label { Text = "Nº Terminal SSTP (SSR):", Location = new Point(10, cy + 3), AutoSize = true });
        _txtCfgSstp.Location = new Point(155, cy); _txtCfgSstp.Width = 140;
        grpCfg.Controls.Add(_txtCfgSstp);

        cy += 30; _chkValTech.Text = "Validar Técnico (TÉCNICO INVÁLIDO)"; _chkValTech.AutoSize = true; _chkValTech.Location = new Point(10, cy);
        cy += 24; _chkValTerm.Text = "Exigir Terminal Cadastrado (NÃO CADASTRADO)"; _chkValTerm.AutoSize = true; _chkValTerm.Location = new Point(10, cy);
        cy += 24; _chkValEprom.Text = "Validar Versão EPROM (EPROM INVÁLIDA)"; _chkValEprom.AutoSize = true; _chkValEprom.Location = new Point(10, cy);
        cy += 24; _chkValSeq.Text = "Validar Nº Sequencial (NUM. SEQ. INVÁLIDO)"; _chkValSeq.AutoSize = true; _chkValSeq.Location = new Point(10, cy);
        cy += 24; _chkAllowReinstall.Text = "Permitir reinstalar linha já instalada"; _chkAllowReinstall.AutoSize = true; _chkAllowReinstall.Location = new Point(10, cy);
        cy += 32;
        var btnSaveCfg = MakeClassicButton("Salvar Políticas SSR", 150, 26, (_, _) =>
        {
            _store.UpdateConfig(c =>
            {
                c.SstpNumber = _txtCfgSstp.Text.Trim();
                c.ValidateTechnician = _chkValTech.Checked;
                c.ValidateTerminal = _chkValTerm.Checked;
                c.ValidateEprom = _chkValEprom.Checked;
                c.ValidateSeq = _chkValSeq.Checked;
                c.AllowReinstallInstalled = _chkAllowReinstall.Checked;
            });
            MessageBox.Show("Configurações do SSR salvas com sucesso.", "SSR", MessageBoxButtons.OK, MessageBoxIcon.Information);
        });
        btnSaveCfg.Location = new Point(10, cy);
        btnSaveCfg.Font = UiBold;

        grpCfg.Controls.AddRange(new Control[] { _chkValTech, _chkValTerm, _chkValEprom, _chkValSeq, _chkAllowReinstall, btnSaveCfg });
        rightStack.Panel2.Controls.Add(grpCfg);

        split.Panel2.Controls.Add(rightStack);
        page.Controls.Add(split);
        return page;
    }

    // ==================== ABA 3: TARIFAÇÃO, BILHETES E SESSÕES ====================
    private TabPage BuildTabTariffsAndSessions()
    {
        var page = new TabPage("3. Tarifação, Bilhetes & Sessões") { BackColor = WinBg, Padding = new Padding(6) };
        var splitV = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 285, BackColor = WinBg };
        var topSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterDistance = 560, BackColor = WinBg };

        // Tabela de tarifação
        var grpTariff = new GroupBox { Text = "Tabela de Tarifação & Prefixos Não Tarifados", Dock = DockStyle.Fill, Padding = new Padding(8) };
        int y = 22;
        grpTariff.Controls.Add(new Label { Text = "Nome:", Location = new Point(10, y + 3), AutoSize = true });
        _txtTariffName.Location = new Point(85, y); _txtTariffName.Width = 260;
        grpTariff.Controls.Add(new Label { Text = "Versão:", Location = new Point(355, y + 3), AutoSize = true });
        _txtTariffVer.Location = new Point(405, y); _txtTariffVer.Width = 50;
        grpTariff.Controls.Add(new Label { Text = "R$/Un:", Location = new Point(460, y + 3), AutoSize = true });
        _txtTariffUnit.Location = new Point(502, y); _txtTariffUnit.Width = 45;

        y += 28;
        grpTariff.Controls.Add(new Label { Text = "Prefixos Grátis:", Location = new Point(10, y + 3), AutoSize = true });
        _txtTariffFree.Location = new Point(105, y); _txtTariffFree.Width = 442;

        y += 28;
        grpTariff.Controls.Add(new Label { Text = "Cadências Autotarifado (JSON):", Location = new Point(10, y), AutoSize = true });
        y += 18;
        _txtTariffCadences.Multiline = true;
        _txtTariffCadences.ScrollBars = ScrollBars.Vertical;
        _txtTariffCadences.Font = MonoFont;
        _txtTariffCadences.BorderStyle = BorderStyle.FixedSingle;
        _txtTariffCadences.Location = new Point(10, y);
        _txtTariffCadences.Size = new Size(537, 118);

        var btnSaveTariff = MakeClassicButton("Salvar Tabela de Tarifação", 170, 25, (_, _) => SaveTariffFromUi());
        btnSaveTariff.Location = new Point(10, y + 124);
        btnSaveTariff.Font = UiBold;

        grpTariff.Controls.AddRange(new Control[]
        {
            _txtTariffName, _txtTariffVer, _txtTariffUnit, _txtTariffFree, _txtTariffCadences, btnSaveTariff
        });
        topSplit.Panel1.Controls.Add(grpTariff);

        // Bilhetes coletados
        var grpRecs = new GroupBox { Text = "Bilhetes de Chamadas Coletados dos TPCIs", Dock = DockStyle.Fill, Padding = new Padding(8) };
        _lvRecords.View = View.Details;
        _lvRecords.FullRowSelect = true;
        _lvRecords.GridLines = true;
        _lvRecords.BorderStyle = BorderStyle.FixedSingle;
        _lvRecords.BackColor = Color.White;
        _lvRecords.Dock = DockStyle.Fill;
        _lvRecords.Columns.Add("Data/Hora", 130);
        _lvRecords.Columns.Add("TPCI", 75);
        _lvRecords.Columns.Add("Tipo", 90);
        _lvRecords.Columns.Add("Número Discado", 120);
        _lvRecords.Columns.Add("Créd.", 50);
        _lvRecords.Columns.Add("Dur.(s)", 55);
        grpRecs.Controls.Add(_lvRecords);
        topSplit.Panel2.Controls.Add(grpRecs);

        splitV.Panel1.Controls.Add(topSplit);

        // Histórico de sessões
        var grpSess = new GroupBox { Text = "Histórico de Sessões de Comunicação & Capturas", Dock = DockStyle.Fill, Padding = new Padding(8) };
        var sessSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterDistance = 680, BackColor = WinBg };

        var pnlSessBtns = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 30 };
        pnlSessBtns.Controls.Add(MakeClassicButton("Atualizar Lista", 105, 23, (_, _) => RefreshSessions()));
        pnlSessBtns.Controls.Add(MakeClassicButton("Exportar Sessão Selecionada (JSON)...", 225, 23, (_, _) => ExportSelectedSession()));

        _lvSessions.View = View.Details;
        _lvSessions.FullRowSelect = true;
        _lvSessions.GridLines = true;
        _lvSessions.BorderStyle = BorderStyle.FixedSingle;
        _lvSessions.BackColor = Color.White;
        _lvSessions.Dock = DockStyle.Fill;
        _lvSessions.Columns.Add("Sessão", 145);
        _lvSessions.Columns.Add("Início", 125);
        _lvSessions.Columns.Add("Transp.", 60);
        _lvSessions.Columns.Add("Modo", 85);
        _lvSessions.Columns.Add("TPCI/Tipo", 80);
        _lvSessions.Columns.Add("RX/TX", 80);
        _lvSessions.Columns.Add("Status / Resumo", 180);
        _lvSessions.SelectedIndexChanged += (_, _) => InspectSelectedSession();

        sessSplit.Panel1.Controls.Add(_lvSessions);
        sessSplit.Panel1.Controls.Add(pnlSessBtns);

        _txtSessionInspect.Multiline = true;
        _txtSessionInspect.ReadOnly = true;
        _txtSessionInspect.ScrollBars = ScrollBars.Both;
        _txtSessionInspect.WordWrap = false;
        _txtSessionInspect.BorderStyle = BorderStyle.FixedSingle;
        _txtSessionInspect.BackColor = Color.White;
        _txtSessionInspect.Font = MonoFont;
        _txtSessionInspect.Dock = DockStyle.Fill;
        _txtSessionInspect.Text = "Selecione uma sessão à esquerda para visualizar todos os pacotes capturados.";
        sessSplit.Panel2.Controls.Add(_txtSessionInspect);

        grpSess.Controls.Add(sessSplit);
        splitV.Panel2.Controls.Add(grpSess);

        page.Controls.Add(splitV);
        return page;
    }

    // ==================== ABA 4: SIMULADOR TIP-200 ====================
    private TabPage BuildTabSimulator()
    {
        var page = new TabPage("4. Simulador TIP-200 (Virtual)") { BackColor = WinBg, Padding = new Padding(10) };

        var grpPhone = new GroupBox
        {
            Text = "Aparelho Telefônico Público Virtual — URMET DARUMA TIP-200",
            Location = new Point(10, 10),
            Size = new Size(560, 440),
        };

        var btnQuick = MakeClassicButton("1-Clique: Ativar Modo Virtual + Emulador SSR", 310, 28, (_, _) => ActivateVirtualMode(true));
        btnQuick.Location = new Point(16, 24);
        btnQuick.Font = UiBold;
        grpPhone.Controls.Add(btnQuick);

        // Chassi limpo do TIP-200
        var chassis = new Panel
        {
            Location = new Point(16, 64),
            Size = new Size(524, 175),
            BackColor = Color.FromArgb(228, 232, 238),
            BorderStyle = BorderStyle.FixedSingle,
        };

        var lblBrand = new Label
        {
            Text = "URMET DARUMA   •   TIP-200 (TPCI)",
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            ForeColor = Color.FromArgb(55, 65, 81),
            Location = new Point(14, 10),
            AutoSize = true,
        };

        var lcdBezel = new Panel
        {
            Location = new Point(14, 34),
            Size = new Size(492, 92),
            BackColor = WinClassicLcdBg,
            BorderStyle = BorderStyle.FixedSingle,
        };

        _lblLcd1.Font = LcdFont;
        _lblLcd1.ForeColor = WinClassicLcdFg;
        _lblLcd1.BackColor = WinClassicLcdBg;
        _lblLcd1.Location = new Point(12, 12);
        _lblLcd1.Size = new Size(464, 30);
        _lblLcd1.Text = "FORA DE OPERACAO";

        _lblLcd2.Font = LcdFont;
        _lblLcd2.ForeColor = WinClassicLcdFg;
        _lblLcd2.BackColor = WinClassicLcdBg;
        _lblLcd2.Location = new Point(12, 46);
        _lblLcd2.Size = new Size(464, 30);
        _lblLcd2.Text = "                ";

        lcdBezel.Controls.AddRange(new Control[] { _lblLcd1, _lblLcd2 });

        _lblSimStatus.Text = "STATUS: FORA DE OPERAÇÃO";
        _lblSimStatus.Font = UiBold;
        _lblSimStatus.ForeColor = Color.DarkRed;
        _lblSimStatus.Location = new Point(14, 138);
        _lblSimStatus.AutoSize = true;

        _lblSimClock.Text = DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss");
        _lblSimClock.Font = MonoFont;
        _lblSimClock.Location = new Point(320, 138);
        _lblSimClock.AutoSize = true;

        chassis.Controls.AddRange(new Control[] { lblBrand, lcdBezel, _lblSimStatus, _lblSimClock });
        grpPhone.Controls.Add(chassis);

        // Botões de operações do TIP-200
        var flwOps = new FlowLayoutPanel
        {
            Location = new Point(14, 250),
            Size = new Size(530, 110),
        };
        flwOps.Controls.Add(MakeClassicButton("Auto-Teste", 125, 32, (_, _) => _simulator.RunAutotest()));
        var bInst = MakeClassicButton("Instalação (00)", 125, 32, (_, _) => SafeAction(() => _simulator.StartCommunication("00")));
        bInst.Font = UiBold;
        flwOps.Controls.Add(bInst);
        flwOps.Controls.Add(MakeClassicButton("Envio Dados (04)", 125, 32, (_, _) => SafeAction(() => _simulator.StartCommunication("04"))));
        flwOps.Controls.Add(MakeClassicButton("Com. Forçada (06)", 125, 32, (_, _) => SafeAction(() => _simulator.StartCommunication("06"))));
        flwOps.Controls.Add(MakeClassicButton("Desativação (05)", 125, 32, (_, _) => SafeAction(() => _simulator.StartCommunication("05"))));
        flwOps.Controls.Add(MakeClassicButton("Falha Cordão (03)", 125, 32, (_, _) => SafeAction(() => _simulator.StartCommunication("03"))));
        grpPhone.Controls.Add(flwOps);

        var lblTip = new Label
        {
            Location = new Point(16, 368),
            Size = new Size(524, 58),
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(240, 246, 255),
            Padding = new Padding(6),
            Text = "Dica de teste: Altere o Registro Técnico à direita para 9999999999 e clique em Instalação (00) para testar a rejeição TÉCNICO INVÁLIDO, ou altere o Terminal TPCI para 999 para testar NÃO CADASTRADO.",
        };
        grpPhone.Controls.Add(lblTip);

        // Painel de configuração do aparelho virtual
        var grpCfg = new GroupBox
        {
            Text = "Parâmetros do Aparelho Virtual",
            Location = new Point(584, 10),
            Size = new Size(420, 290),
        };

        void AddRow(int rowY, string label, TextBox box, string defVal)
        {
            grpCfg.Controls.Add(new Label { Text = label, Location = new Point(14, rowY + 3), AutoSize = true });
            box.Location = new Point(175, rowY);
            box.Width = 220;
            box.Text = defVal;
            grpCfg.Controls.Add(box);
        }

        AddRow(28, "Terminal TPCI (Linha):", _txtSimTerm, "101");
        AddRow(62, "Terminal SSTP (SSR):", _txtSimSstp, "200");
        AddRow(96, "Registro Técnico (10 dig):", _txtSimTech, "0000011234");
        AddRow(130, "Número de Série:", _txtSimSerial, "TIP200-TESTE-01");
        AddRow(164, "Versão EPROM:", _txtSimEprom, "0100");

        var btnApplySim = MakeClassicButton("Aplicar no TIP-200 Virtual", 200, 28, (_, _) =>
        {
            _simulator.TerminalNumber = _txtSimTerm.Text.Trim();
            _simulator.SstpNumber = _txtSimSstp.Text.Trim();
            _simulator.TechnicianReg = _txtSimTech.Text.Trim();
            _simulator.SerialNumber = _txtSimSerial.Text.Trim();
            _simulator.EpromVersion = _txtSimEprom.Text.Trim();
            MessageBox.Show("Parâmetros aplicados ao TIP-200 virtual.", "Simulador", MessageBoxButtons.OK, MessageBoxIcon.Information);
        });
        btnApplySim.Location = new Point(175, 206);
        btnApplySim.Font = UiBold;
        grpCfg.Controls.Add(btnApplySim);

        page.Controls.Add(grpPhone);
        page.Controls.Add(grpCfg);
        return page;
    }

    // ==================== ABA 5: GUIA DE BANCADA ====================
    private TabPage BuildTabBenchGuide()
    {
        var page = new TabPage("5. Guia de Bancada & Oráculos") { BackColor = WinBg, Padding = new Padding(8) };

        var txt = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.White,
            Font = MonoFont,
            Dock = DockStyle.Fill,
            Text = string.Join(Environment.NewLine, new[]
            {
                "================================================================================",
                "  GUIA PRÁTICO DE BANCADA — DARUMA TIP-200 (MANUAL DMT 289-002 / CPqD SSR)",
                "================================================================================",
                "",
                "1. REQUISITOS ELÉTRICOS DA LINHA (Manual Seção 2.1):",
                "   - Tensão de alimentação: 44 VDC a 52 VDC (aceito de 30 VDC a 104 VDC).",
                "   - Corrente de enlace:    20 mA a 70 mA (ponte de 2 x 250 Ohms).",
                "   - Polaridade na entrada: Indiferente (fios A/B).",
                "   - Taxação (Teletarifado): Inversão de polaridade >= 600 ms ou pulso 12 kHz >= 90 ms.",
                "   - Em bancada, prefira programar como AUTOTARIFADO no SSR.",
                "",
                "2. LIGAÇÃO FÍSICA RECOMENDADA:",
                "   - TIP-200  ---> Ramal 101 de um PABX analógico (ou porta FXS de ATA VoIP).",
                "   - Modem USB/Serial 56k (ligado ao PC) ---> Ramal 200 do mesmo PABX.",
                "",
                "3. COMO CAPTURAR OS BYTES REAIS DO TELEFONE (ENGENHARIA REVERSA):",
                "   a) No topo deste programa, selecione Motor SSR = 'Sniffer Passivo'.",
                "   b) Na Aba 1, selecione a porta COMx do seu modem e o perfil 'ITU V.22 - 1200 bps'.",
                "   c) Clique em 'Conectar COM' e confirme 'OK' no Console AT.",
                "   d) No TIP-200 físico: segure F4 (Volume), tire o monofone do gancho,",
                "      digite o Registro Técnico (10 dígitos) -> AUTO-TESTE -> verifique MODEM OK.",
                "   e) Entre em INSTALAÇÃO -> TERMINAL TPCI = 101 -> TERMINAL SSTP = 200 -> acione o gancho.",
                "",
                "4. MAPA DE ORÁCULOS DO VISOR DO TIP-200 (Seções 4.8.3 e 4.8.4):",
                "   - SSTP OCUPADO       -> Linha/ramal do modem ocupada.",
                "   - SSTP NÃO RESPONDE  -> Modem não recebeu RING ou não atendeu com ATA.",
                "   - FALHA DE ENLACE    -> Modems não fecharam portadora! Teste os outros perfis",
                "                           (USR &Q0, V.23 1200/75, Bell 212A, V.21 300) até ver CONNECT.",
                "   - FALHA DE PROTOCOLO -> SUCESSO FÍSICO! Os modems conectaram a 1200 bps!",
                "                           Exporte a sessão em JSON na Aba 1 ou 3 para analisarmos os bytes!",
                "   - TÉCNICO INVÁLIDO   -> Protocolo já aceito! Cadastre o código+senha na Aba 2.",
                "   - NÃO CADASTRADO     -> Cadastre o número do Terminal TPCI na Aba 2.",
                "   - EST. SSTP INVÁLIDO -> Terminal já instalado; clique em 'Colocar Pendente' na Aba 2.",
                "   - INICIANDO TABELA.. -> Autenticação OK; SSR transferindo tabela de tarifação!",
            }),
        };

        page.Controls.Add(txt);
        return page;
    }

    // ==================== LÓGICA & EVENTOS ====================
    private void LoadInitialData()
    {
        foreach (var p in ModemGateway.Presets) _cboPreset.Items.Add(p);
        _cboPreset.SelectedIndex = 0;

        RefreshPorts();
        RefreshConfigUi();
        RefreshDataViews();
        UpdateModemStatusUi(_gateway.GetStatus());
        UpdateSimulatorUi(_simulator.GetSnapshot());
    }

    private void RefreshPorts()
    {
        _cboPort.Items.Clear();
        var ports = ModemGateway.ListPorts();
        if (ports.Length == 0) _cboPort.Items.Add("(Nenhuma porta COM)");
        else foreach (var p in ports) _cboPort.Items.Add(p);
        _cboPort.SelectedIndex = 0;
    }

    private void OnPresetSelected()
    {
        if (_cboPreset.SelectedItem is not ModemPreset p) return;
        _lblPresetDesc.Text = $"{p.Description}\r\nAT: {string.Join(" | ", p.InitCommands)}";
        _cboBaud.SelectedItem = p.BaudRate.ToString();
    }

    private void RefreshConfigUi()
    {
        var cfg = _store.GetConfig();
        _cboGlobalMode.SelectedIndex = cfg.ProtocolMode switch
        {
            "auto_reply" => 1,
            "ssr_emulator" => 2,
            _ => 0,
        };
        _txtCfgSstp.Text = cfg.SstpNumber;
        _chkValTech.Checked = cfg.ValidateTechnician;
        _chkValTerm.Checked = cfg.ValidateTerminal;
        _chkValEprom.Checked = cfg.ValidateEprom;
        _chkValSeq.Checked = cfg.ValidateSeq;
        _chkAllowReinstall.Checked = cfg.AllowReinstallInstalled;
        _stMode.Text = $"Motor: {_cboGlobalMode.SelectedItem}";
    }

    private void OnGlobalModeChanged()
    {
        var mode = _cboGlobalMode.SelectedIndex switch
        {
            1 => "auto_reply",
            2 => "ssr_emulator",
            _ => "sniffer",
        };
        _store.UpdateConfig(c => c.ProtocolMode = mode);
        _stMode.Text = $"Motor: {_cboGlobalMode.SelectedItem}";
    }

    private void ConnectSelectedSerial()
    {
        var port = _cboPort.SelectedItem?.ToString() ?? "";
        if (string.IsNullOrWhiteSpace(port) || port.StartsWith('('))
        {
            MessageBox.Show("Nenhuma porta COM válida selecionada.", "Modem", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var preset = _cboPreset.SelectedItem as ModemPreset ?? ModemGateway.Presets[0];
        int baud = int.TryParse(_cboBaud.SelectedItem?.ToString(), out int b) ? b : 9600;
        string framing = _cboFraming.SelectedItem?.ToString() ?? "8N1";

        SafeAction(() => _gateway.ConnectSerial(port, preset, baud, framing, _chkAutoAnswer.Checked, (int)_numRings.Value));
    }

    private void ActivateVirtualMode(bool enableEmulatorMode)
    {
        if (enableEmulatorMode)
        {
            _cboGlobalMode.SelectedIndex = 2; // Emulador SSR
        }
        _gateway.ConnectVirtual(_simulator.OnBytesFromSsr, _simulator.OnSsrHangup);
    }

    private void UpdateModemStatusUi(ModemStatusSnapshot st)
    {
        _stModem.Text = st.State switch
        {
            "disconnected" => "DESCONECTADO",
            "idle" => $"AGUARDANDO ({st.Port})",
            "ringing" => $"RING #{st.RingCount}!",
            "dialing" => "DISCANDO (07)...",
            "online" => $"ONLINE • {st.ConnectBanner}",
            _ => st.State,
        };
        _stModem.ForeColor = st.State == "online" ? Color.DarkGreen : (st.State == "ringing" ? Color.DarkGoldenrod : Color.Black);

        void SetLed(ToolStripStatusLabel l, bool on)
        {
            l.BackColor = on ? Color.LightGreen : WinBg;
            l.ForeColor = on ? Color.DarkGreen : Color.Gray;
        }
        SetLed(_stCd, st.Cd);
        SetLed(_stRi, st.Ri);
        SetLed(_stDsr, st.Dsr);
        SetLed(_stCts, st.Cts);

        _stSession.Text = st.CurrentSessionId is not null ? $"Sessão ativa: {st.CurrentSessionId}" : "Sessão: nenhuma";
    }

    private void AppendAtLog(string dir, string text)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] {dir,-6} {text}{Environment.NewLine}";
        _txtAtLog.AppendText(line);
    }

    private void AppendSnifferRow(CaptureEvent ev)
    {
        var dt = DateTimeOffset.FromUnixTimeMilliseconds(ev.TsMs).ToLocalTime();
        var item = new ListViewItem(dt.ToString("HH:mm:ss.fff"));
        item.SubItems.Add(ev.Direction);
        item.SubItems.Add(ev.Length.ToString());
        item.SubItems.Add(ev.HexData);
        item.SubItems.Add(ev.AsciiPreview);
        item.SubItems.Add(ev.Note);

        item.BackColor = ev.Direction switch
        {
            "RX" => Color.FromArgb(232, 244, 255),
            "TX" => Color.FromArgb(255, 248, 224),
            "EVENT" => Color.FromArgb(245, 238, 255),
            _ => Color.White,
        };
        _lvSniffer.Items.Add(item);
        item.EnsureVisible();
    }

    private void SendManualQuick(string hex, string note)
    {
        var sid = _gateway.CurrentSessionId;
        if (sid is null)
        {
            MessageBox.Show("Nenhuma chamada online ativa (CONNECT) para transmitir bytes.", "TX Manual", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        SafeAction(() => _engine.SendManual(sid, ProtocolAnalyzer.ParseHexString(hex), note));
    }

    private void SendManualFromBar()
    {
        var sid = _gateway.CurrentSessionId;
        if (sid is null)
        {
            MessageBox.Show("Nenhuma chamada online ativa (CONNECT) para transmitir bytes.", "TX Manual", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        SafeAction(() =>
        {
            byte[] raw = (_cboTxFormat.SelectedItem?.ToString() == "ASCII")
                ? Encoding.Latin1.GetBytes(_txtTxPayload.Text)
                : ProtocolAnalyzer.ParseHexString(_txtTxPayload.Text);
            _engine.SendManual(sid, raw, "TX Manual");
        });
    }

    private void RunAnalyzer()
    {
        SafeAction(() =>
        {
            var raw = ProtocolAnalyzer.ParseHexString(_txtAnalyzeIn.Text);
            var rep = ProtocolAnalyzer.Analyze(raw);
            _txtAnalyzeOut.Text = rep.ToFormattedText();
        });
    }

    private void RefreshDataViews()
    {
        RefreshTerminals();
        RefreshTechnicians();
        RefreshRules();
        RefreshTariffUi();
        RefreshRecords();
        RefreshSessions();
    }

    private void RefreshTerminals()
    {
        _lvTerminals.Items.Clear();
        foreach (var t in _store.ListTerminals())
        {
            var it = new ListViewItem(t.TerminalNumber) { Tag = t.Id };
            it.SubItems.Add($"{t.SerialNumber} ({t.EpromVersion})");
            it.SubItems.Add(t.Status.ToUpperInvariant());
            it.SubItems.Add(t.BillingMode);
            it.SubItems.Add(t.MediaMessage);
            it.SubItems.Add(t.SeqNumber.ToString());
            it.SubItems.Add(string.IsNullOrEmpty(t.LastCommAt) ? "Nunca" : $"{t.LastCommAt} ({t.LastCommType})");
            _lvTerminals.Items.Add(it);
        }
    }

    private void RefreshTechnicians()
    {
        _lvTechs.Items.Clear();
        foreach (var t in _store.ListTechnicians())
        {
            var it = new ListViewItem(t.FullReg) { Tag = t.Id };
            it.SubItems.Add(t.Name);
            _lvTechs.Items.Add(it);
        }
    }

    private void RefreshRules()
    {
        _suppressRuleCheck = true;
        _lvRules.Items.Clear();
        foreach (var r in _store.ListRules())
        {
            var it = new ListViewItem(r.Name) { Tag = r.Id, Checked = r.Enabled };
            it.SubItems.Add(r.MatchType);
            it.SubItems.Add(r.MatchValue);
            it.SubItems.Add(r.ReplyHex);
            it.SubItems.Add($"{r.DelayMs} ms");
            _lvRules.Items.Add(it);
        }
        _suppressRuleCheck = false;
    }

    private void RefreshTariffUi()
    {
        var t = _store.GetDefaultTariff();
        _txtTariffName.Text = t.Name;
        _txtTariffVer.Text = t.Version;
        _txtTariffUnit.Text = t.UnitValueBrl.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        _txtTariffFree.Text = string.Join(", ", t.FreePrefixes);
        _txtTariffCadences.Text = JsonSerializer.Serialize(t.Cadences, new JsonSerializerOptions { WriteIndented = true });
    }

    private void SaveTariffFromUi()
    {
        SafeAction(() =>
        {
            var cadences = JsonSerializer.Deserialize<List<TariffCadence>>(_txtTariffCadences.Text) ?? new();
            var free = _txtTariffFree.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            double unitVal = double.Parse(_txtTariffUnit.Text.Replace(',', '.'), System.Globalization.CultureInfo.InvariantCulture);
            _store.UpdateTariff(new TariffTable
            {
                Id = 1,
                Name = _txtTariffName.Text.Trim(),
                Version = _txtTariffVer.Text.Trim(),
                UnitValueBrl = unitVal,
                FreePrefixes = free,
                Cadences = cadences,
            });
            MessageBox.Show("Tabela de tarifação salva com sucesso.", "Tarifação", MessageBoxButtons.OK, MessageBoxIcon.Information);
        });
    }

    private void RefreshRecords()
    {
        _lvRecords.Items.Clear();
        foreach (var r in _store.ListCallRecords())
        {
            var it = new ListViewItem(r.RecordedAt);
            it.SubItems.Add(r.TerminalNumber);
            it.SubItems.Add(r.CallType);
            it.SubItems.Add(r.DialedNumber);
            it.SubItems.Add(r.CreditsUsed.ToString());
            it.SubItems.Add(r.DurationSec.ToString());
            _lvRecords.Items.Add(it);
        }
    }

    private void RefreshSessions()
    {
        _lvSessions.Items.Clear();
        foreach (var s in _store.ListSessions())
        {
            var it = new ListViewItem(s.SessionId) { Tag = s.SessionId };
            it.SubItems.Add(s.StartedAt);
            it.SubItems.Add(s.Transport);
            it.SubItems.Add(s.ProtocolMode);
            it.SubItems.Add($"{s.TerminalNumber}/{s.CommType}");
            it.SubItems.Add($"{s.BytesRx}/{s.BytesTx}");
            it.SubItems.Add($"{s.Status.ToUpperInvariant()} {s.Summary}");
            _lvSessions.Items.Add(it);
        }
    }

    private void InspectSelectedSession()
    {
        if (_lvSessions.SelectedItems.Count == 0) return;
        var sid = _lvSessions.SelectedItems[0].Tag?.ToString() ?? "";
        var s = _store.GetSession(sid);
        if (s is null) return;
        var sb = new StringBuilder();
        sb.AppendLine($"Sessão: {s.SessionId} | Modo: {s.ProtocolMode} | Status: {s.Status}");
        sb.AppendLine(new string('-', 72));
        foreach (var ev in s.Events)
        {
            var dt = DateTimeOffset.FromUnixTimeMilliseconds(ev.TsMs).ToLocalTime();
            sb.AppendLine($"[{dt:HH:mm:ss.fff}] {ev.Direction,-5} {ev.HexData}  | {ev.AsciiPreview} | {ev.Note}");
        }
        _txtSessionInspect.Text = sb.ToString();
    }

    private void ExportActiveSession()
    {
        var sid = _gateway.CurrentSessionId ?? _store.ListSessions().FirstOrDefault()?.SessionId;
        if (string.IsNullOrEmpty(sid))
        {
            MessageBox.Show("Nenhuma sessão registrada para exportar.", "Exportar", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        SaveSessionJsonDialog(sid);
    }

    private void ExportSelectedSession()
    {
        if (_lvSessions.SelectedItems.Count == 0)
        {
            MessageBox.Show("Selecione uma sessão na tabela primeiro.", "Exportar", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        SaveSessionJsonDialog(_lvSessions.SelectedItems[0].Tag!.ToString()!);
    }

    private void SaveSessionJsonDialog(string sessionId)
    {
        using var dlg = new SaveFileDialog
        {
            Filter = "Arquivos JSON (*.json)|*.json",
            FileName = $"captura_{sessionId}.json",
        };
        if (dlg.ShowDialog() == DialogResult.OK)
        {
            File.WriteAllText(dlg.FileName, _store.ExportSessionJson(sessionId));
            MessageBox.Show($"Captura salva em:\n{dlg.FileName}", "Exportar JSON", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private void UpdateSimulatorUi(Tip200StateSnapshot st)
    {
        _lblLcd1.Text = st.Line1;
        _lblLcd2.Text = st.Line2;
        _lblSimClock.Text = st.ClockStr;
        _lblSimStatus.Text = st.Installed ? "STATUS: EM OPERAÇÃO" : "STATUS: FORA DE OPERAÇÃO";
        _lblSimStatus.ForeColor = st.Installed ? Color.DarkGreen : Color.DarkRed;
    }

    private static void SafeAction(Action act)
    {
        try { act(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Atenção", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _clockTimer.Stop();
        _gateway.Dispose();
        base.OnFormClosing(e);
    }
}
