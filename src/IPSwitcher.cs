// ============================================================
//  Network Node Controller v2 —— 网关一键切换（Windows 版）
//  在 v1 基础上优化：
//   · 真实成功判定：命令退出码 + 配置回读 + 网关 ping 验证，失败自动回滚
//   · 输入校验（IP/掩码/网关同网段等），杜绝命令拼接注入
//   · 配置固定存 %AppData%\IPSwitcher\config.json，自动迁移旧 config.json
//   · 当前状态可见（界面顶部 + 托盘菜单打勾 + 托盘悬停提示）
//   · 托盘右键一键切换、撤销上次切换、切换日志
//   · IP 不变时只切默认路由（网关），断网窗口更短
//   · IPv6 禁用改为可选开关（默认关）；DNS 独立设置，支持主+备
//   · 热键冲突明确提示、防长按重复触发、防重复启动
//   · 可选开机自启（计划任务，登录后自动进托盘，不弹 UAC）
//   · 离线模式：去掉网关断外网保留局域网（Ctrl+Alt+4）；彻底断网禁用网卡（Ctrl+Alt+5）
//   · 命令行：IPSwitcher.exe --tray / --mode 1|2|3|4|5（可做桌面快捷方式）
//  编译：.NET Framework 4.x 或 .NET 6+ (net*-windows) WinForms 均可
// ============================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace IPSwitcher
{
    static class Program
    {
        private static Mutex singleMutex;

        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // 单实例检查（在提权前做，重复启动不弹 UAC，直接唤起已有窗口）
            bool createdNew;
            singleMutex = new Mutex(true, "IPSwitcher_SingleInstance_v2", out createdNew);
            if (!createdNew)
            {
                // 给提权子进程留一点时间：父进程刚释放互斥锁时重试几秒
                bool acquired = false;
                for (int i = 0; i < 30; i++)
                {
                    try { if (singleMutex.WaitOne(100)) { acquired = true; break; } }
                    catch (AbandonedMutexException) { acquired = true; break; }
                }
                if (!acquired)
                {
                    try
                    {
                        using (EventWaitHandle ev = EventWaitHandle.OpenExisting("IPSwitcher_ShowWindow_v2"))
                            ev.Set();
                    }
                    catch { }
                    return;
                }
            }

            // UAC 提权（改网络配置需要管理员权限）
            WindowsPrincipal principal = new WindowsPrincipal(WindowsIdentity.GetCurrent());
            if (!principal.IsInRole(WindowsBuiltInRole.Administrator))
            {
                ProcessStartInfo startInfo = new ProcessStartInfo();
                startInfo.UseShellExecute = true;
                startInfo.FileName = Application.ExecutablePath;
                startInfo.Arguments = string.Join(" ", args);
                startInfo.Verb = "runas";
                try { Process.Start(startInfo); } catch { }
                singleMutex.ReleaseMutex();
                return;
            }

            Application.Run(new MainForm(args));
            GC.KeepAlive(singleMutex);
        }
    }

    public class AppConfig
    {
        public string Mode1Name { get; set; }
        public string Mode1IP { get; set; }
        public string Mode1Mask { get; set; }
        public string Mode1Gateway { get; set; }
        public string Mode1Dns { get; set; }
        public string Mode2Name { get; set; }
        public string Mode2IP { get; set; }
        public string Mode2Mask { get; set; }
        public string Mode2Gateway { get; set; }
        public string Mode2Dns { get; set; }
        public string LastAdapter { get; set; }
        public bool DisableIPv6 { get; set; }
        public bool CloseToTray { get; set; }

        public AppConfig()
        {
            Mode1Name = "主线路";
            Mode1IP = "192.168.5.127";
            Mode1Mask = "255.255.255.0";
            Mode1Gateway = "192.168.5.2";
            Mode1Dns = "192.168.5.2,223.5.5.5";
            Mode2Name = "副线路";
            Mode2IP = "192.168.5.127";
            Mode2Mask = "255.255.255.0";
            Mode2Gateway = "192.168.5.7";
            Mode2Dns = "192.168.5.7,223.5.5.5";
            LastAdapter = "";
            DisableIPv6 = false; // v2 改为可选，默认不禁用 IPv6
            CloseToTray = true; // 点关闭默认隐藏到托盘，可在界面改成直接退出
        }
    }

    /// <summary>网卡当前实际配置快照（用于状态显示与失败回滚）</summary>
    public class NetSnapshot
    {
        public string Adapter;
        public bool IsDhcp;
        public string IP;
        public string Mask;
        public string Gateway;
        public List<string> DnsList = new List<string>();
        public bool IsDynamicDns;
        public bool IsEnabled = true;
    }

    public class CmdResult
    {
        public int ExitCode;
        public string Output;
        public bool TimedOut;
        public bool Success { get { return !TimedOut && ExitCode == 0; } }
    }

    public class MainForm : Form
    {
        private ComboBox cmbAdapters;
        private int selectedMode;
        private MaterialButton[] modeButtons;
        private Label lblCurrentDot;
        private Label lblCurrentSub;
        private TextBox txtName;
        private TextBox txtIP;
        private TextBox txtMask;
        private TextBox txtGateway;
        private TextBox txtDns;
        private CheckBox chkDisableIPv6;
        private CheckBox chkAutoStart;
        private CheckBox chkCloseToTray;
        private Button btnApply;
        private Button btnSave;
        private Button btnUndo;
        private Button btnClose;
        private Label lblTitle;
        private Label lblCurrent;
        private Label lblStatus;
        private Label lblHotkeyInfo;

        private NotifyIcon notifyIcon;
        private ContextMenuStrip trayMenu;
        private ToolStripMenuItem trayMode1, trayMode2, trayMode3, trayMode4, trayMode5, trayUndo;

        private AppConfig config;
        private readonly string configDir;
        private readonly string configPath;
        private readonly string logPath;
        private readonly List<string> adapterNames = new List<string>();
        private NetSnapshot lastSnapshot;   // 上次切换前的配置（撤销用）
        private bool switching;
        private bool exiting;
        private bool balloonShown;
        private bool suppressAutoStartEvent;
        private EventWaitHandle showEvent;

        // Google Material 配色
        private Color bgColor = Color.FromArgb(248, 249, 250);
        private Color cardColor = Color.White;
        private Color accentColor = Color.FromArgb(26, 115, 232);   // Google Blue
        private Color textColor = Color.FromArgb(32, 33, 36);
        private Color subTextColor = Color.FromArgb(95, 99, 104);
        private Color borderColor = Color.FromArgb(218, 220, 224);
        private Color inputBgColor = Color.White;

        [DllImport("user32.dll")]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, int fsModifiers, int vk);
        [DllImport("user32.dll")]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        const int MOD_ALT = 0x0001;
        const int MOD_CONTROL = 0x0002;
        const int MOD_NOREPEAT = 0x4000;
        const int HOTKEY_MODE1_ID = 9001;
        const int HOTKEY_MODE2_ID = 9002;
        const int HOTKEY_MODE3_ID = 9003;
        const int HOTKEY_MODE4_ID = 9004;
        const int HOTKEY_MODE5_ID = 9005;
        const int WM_HOTKEY = 0x0312;

        public const int WM_NCLBUTTONDOWN = 0xA1;
        public const int HT_CAPTION = 0x2;

        [DllImport("user32.dll")]
        public static extern int SendMessage(IntPtr hWnd, int Msg, int wParam, int lParam);
        [DllImport("user32.dll")]
        public static extern bool ReleaseCapture();

        public MainForm(string[] args)
        {
            configDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IPSwitcher");
            configPath = Path.Combine(configDir, "config.json");
            logPath = Path.Combine(configDir, "switch.log");

            InitializeComponent();
            LoadConfig();
            LoadAdapters();
            RefreshModeItems();
            SelectMode(0);
            chkDisableIPv6.Checked = config.DisableIPv6;
            chkCloseToTray.Checked = config.CloseToTray;
            RefreshCurrentStatus();
            CheckAutoStartState();

            // 全局热键 Ctrl+Alt+1/2/3，注册失败要明确告诉用户
            List<string> failed = new List<string>();
            if (!RegisterHotKey(this.Handle, HOTKEY_MODE1_ID, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (int)Keys.D1))
                failed.Add("Ctrl+Alt+1");
            if (!RegisterHotKey(this.Handle, HOTKEY_MODE2_ID, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (int)Keys.D2))
                failed.Add("Ctrl+Alt+2");
            if (!RegisterHotKey(this.Handle, HOTKEY_MODE3_ID, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (int)Keys.D3))
                failed.Add("Ctrl+Alt+3");
            if (!RegisterHotKey(this.Handle, HOTKEY_MODE4_ID, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (int)Keys.D4))
                failed.Add("Ctrl+Alt+4");
            if (!RegisterHotKey(this.Handle, HOTKEY_MODE5_ID, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (int)Keys.D5))
                failed.Add("Ctrl+Alt+5");
            if (failed.Count > 0)
                SetStatus("热键 " + string.Join("、", failed.ToArray()) + " 已被其他程序占用，热键切换不可用（托盘菜单仍可切换）。", Color.FromArgb(227, 116, 0));

            // 单实例唤起信号
            bool created;
            showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "IPSwitcher_ShowWindow_v2", out created);
            Thread t = new Thread(delegate ()
            {
                while (!exiting)
                {
                    if (showEvent.WaitOne(500))
                    {
                        try { this.BeginInvoke(new Action(ShowMainForm)); } catch { }
                    }
                }
            });
            t.IsBackground = true;
            t.Start();

            // 命令行参数：--tray 静默进托盘；--mode 1|2|3|4|5 启动即切换（4=离线保留局域网，5=彻底断网）
            bool startTray = false;
            int startMode = -1;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--tray") startTray = true;
                if (args[i] == "--mode" && i + 1 < args.Length)
                {
                    int m;
                    if (int.TryParse(args[i + 1], out m) && m >= 1 && m <= 5) startMode = m - 1;
                }
            }
            if (startTray || startMode >= 0)
            {
                this.Shown += delegate { this.Hide(); };
            }
            if (startMode >= 0)
            {
                int mode = startMode;
                this.Shown += async delegate { await SwitchModeAsync(mode, true); };
            }
        }

        private void InitializeComponent()
        {
            this.Text = "网关切换";
            this.Size = new Size(460, 792);
            this.FormBorderStyle = FormBorderStyle.None;
            this.StartPosition = FormStartPosition.CenterScreen;
            this.BackColor = bgColor;
            this.ForeColor = textColor;
            this.ShowInTaskbar = true;
            this.AutoScaleMode = AutoScaleMode.Dpi;
            try { this.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            this.MouseDown += new MouseEventHandler(Form_MouseDown);

            Font titleFont = new Font("Microsoft YaHei UI", 20F, FontStyle.Bold);
            Font subFont = new Font("Microsoft YaHei UI", 9F);
            Font labelFont = new Font("Microsoft YaHei UI", 9F);
            Font inputFont = new Font("Consolas", 10.5F);
            Font nameFont = new Font("Microsoft YaHei UI", 10.5F);
            int pad = 24, contentW = this.Width - pad * 2;

            // ---- 头部 ----
            PictureBox picIcon = new PictureBox();
            picIcon.Size = new Size(44, 44);
            picIcon.Location = new Point(pad, 22);
            picIcon.SizeMode = PictureBoxSizeMode.StretchImage;
            try { picIcon.Image = Icon.ExtractAssociatedIcon(Application.ExecutablePath).ToBitmap(); } catch { }
            picIcon.MouseDown += new MouseEventHandler(Form_MouseDown);
            this.Controls.Add(picIcon);

            lblTitle = new Label();
            lblTitle.Text = "网关切换";
            lblTitle.Font = titleFont;
            lblTitle.ForeColor = textColor;
            lblTitle.AutoSize = true;
            lblTitle.Location = new Point(pad + 56, 20);
            lblTitle.MouseDown += new MouseEventHandler(Form_MouseDown);
            this.Controls.Add(lblTitle);

            Label lblSub = new Label();
            lblSub.Text = "IPSwitcher · v2.4.0";
            lblSub.Font = subFont;
            lblSub.ForeColor = subTextColor;
            lblSub.AutoSize = true;
            lblSub.Location = new Point(pad + 58, 58);
            this.Controls.Add(lblSub);

            MaterialButton btnMin = new MaterialButton();
            btnMin.Text = "—";
            btnMin.Font = new Font("Segoe UI", 11F);
            btnMin.Size = new Size(34, 34);
            btnMin.Radius = 17;
            btnMin.Location = new Point(this.Width - pad - 76, 24);
            btnMin.FillColor = cardColor;
            btnMin.BorderColor = borderColor;
            btnMin.ForeColor = subTextColor;
            btnMin.Click += delegate { this.WindowState = FormWindowState.Minimized; };
            this.Controls.Add(btnMin);

            btnClose = new MaterialButton();
            btnClose.Text = "✕";
            btnClose.Font = new Font("Segoe UI", 11F);
            btnClose.Size = new Size(34, 34);
            ((MaterialButton)btnClose).Radius = 17;
            btnClose.Location = new Point(this.Width - pad - 34, 24);
            ((MaterialButton)btnClose).FillColor = cardColor;
            ((MaterialButton)btnClose).BorderColor = borderColor;
            btnClose.ForeColor = Color.FromArgb(217, 48, 37);
            btnClose.Click += new EventHandler(delegate
            {
                if (config != null && config.CloseToTray) HideToTray();
                else ExitApplication();
            });
            this.Controls.Add(btnClose);

            // ---- 当前状态卡片 ----
            RoundedPanel statusCard = new RoundedPanel();
            statusCard.Location = new Point(pad, 92);
            statusCard.Size = new Size(contentW, 72);
            statusCard.FillColor = cardColor;
            statusCard.BorderColor = borderColor;
            statusCard.Radius = 16;
            this.Controls.Add(statusCard);

            lblCurrentDot = new Label();
            lblCurrentDot.Text = "●";
            lblCurrentDot.Font = new Font("Segoe UI", 14F);
            lblCurrentDot.ForeColor = Color.FromArgb(24, 128, 56);
            lblCurrentDot.AutoSize = true;
            lblCurrentDot.Location = new Point(18, 22);
            statusCard.Controls.Add(lblCurrentDot);

            lblCurrent = new Label();
            lblCurrent.Text = "当前状态读取中…";
            lblCurrent.Font = new Font("Microsoft YaHei UI", 13F, FontStyle.Bold);
            lblCurrent.ForeColor = textColor;
            lblCurrent.AutoSize = true;
            lblCurrent.Location = new Point(46, 12);
            statusCard.Controls.Add(lblCurrent);

            lblCurrentSub = new Label();
            lblCurrentSub.Text = "";
            lblCurrentSub.Font = subFont;
            lblCurrentSub.ForeColor = subTextColor;
            lblCurrentSub.AutoSize = true;
            lblCurrentSub.Location = new Point(46, 42);
            statusCard.Controls.Add(lblCurrentSub);

            MaterialButton btnSub = new MaterialButton();
            btnSub.Text = "YAML 工具";
            btnSub.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);
            btnSub.Size = new Size(88, 36);
            btnSub.Radius = 18;
            btnSub.Location = new Point(contentW - 104, 18);
            btnSub.FillColor = Color.FromArgb(232, 240, 254);
            btnSub.BorderColor = Color.FromArgb(232, 240, 254);
            btnSub.ForeColor = accentColor;
            btnSub.Click += delegate { OpenSubscriptionConverter(); };
            statusCard.Controls.Add(btnSub);

            // ---- 网卡 ----
            int y = 182;
            AddLabel("目标网卡", pad, y, labelFont);
            cmbAdapters = CreateComboBox(pad, y + 22, contentW, nameFont);
            cmbAdapters.SelectedIndexChanged += delegate { RefreshCurrentStatus(); };
            this.Controls.Add(cmbAdapters);

            // ---- 模式分段选择 ----
            y = 256;
            RoundedPanel seg = new RoundedPanel();
            seg.Location = new Point(pad, y);
            seg.Size = new Size(contentW, 44);
            seg.FillColor = Color.FromArgb(232, 234, 237);
            seg.BorderColor = Color.FromArgb(232, 234, 237);
            seg.Radius = 22;
            this.Controls.Add(seg);

            modeButtons = new MaterialButton[5];
            int segW = (contentW - 8) / 5;
            for (int i = 0; i < 5; i++)
            {
                int idx = i;
                MaterialButton b = new MaterialButton();
                b.Size = new Size(segW, 36);
                b.Location = new Point(4 + i * segW, 4);
                b.Radius = 18;
                b.Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold);
                b.IconKind = idx;
                b.Click += delegate { SelectMode(idx); };
                modeButtons[i] = b;
                seg.Controls.Add(b);
            }

            Label lblSegHint = new Label();
            lblSegHint.Text = "离线 = 断外网保留局域网 · 断网 = 禁用网卡";
            lblSegHint.Font = new Font("Microsoft YaHei UI", 8.5F);
            lblSegHint.ForeColor = Color.FromArgb(128, 134, 139);
            lblSegHint.AutoSize = true;
            lblSegHint.Location = new Point(pad + 88, 308);
            this.Controls.Add(lblSegHint);

            // ---- 输入字段 ----
            y = 336;
            AddLabel("模式名称", pad, y, labelFont);
            txtName = CreateTextField(pad, y + 22, contentW, nameFont);

            int halfW = (contentW - 12) / 2;
            y = 412;
            AddLabel("IPv4 地址", pad, y, labelFont);
            txtIP = CreateTextField(pad, y + 22, halfW, inputFont);
            AddLabel("子网掩码", pad + halfW + 12, y, labelFont);
            txtMask = CreateTextField(pad + halfW + 12, y + 22, halfW, inputFont);

            y = 488;
            AddLabel("网关", pad, y, labelFont);
            txtGateway = CreateTextField(pad, y + 22, halfW, inputFont);
            AddLabel("DNS（主, 备）", pad + halfW + 12, y, labelFont);
            txtDns = CreateTextField(pad + halfW + 12, y + 22, halfW, new Font("Consolas", 9.5F));

            // DNS1 自动跟随网关：网关改动时，若 DNS1 等于旧网关则同步更新
            string lastGateway = "";
            txtGateway.Enter += delegate { lastGateway = txtGateway.Text.Trim(); };
            txtGateway.TextChanged += delegate
            {
                string[] parts = txtDns.Text.Split(',');
                if (parts.Length > 0 && parts[0].Trim() == lastGateway && lastGateway.Length > 0)
                {
                    string rest = parts.Length > 1 ? "," + string.Join(",", parts, 1, parts.Length - 1) : "";
                    txtDns.Text = txtGateway.Text.Trim() + rest;
                }
                lastGateway = txtGateway.Text.Trim();
            };

            // ---- 选项（短标题 + 说明，不再截断）----
            y = 564;
            chkDisableIPv6 = CreateOption(pad, y, "切换时禁用 IPv6", "防止流量绕过所选网关");
            y = 598;
            chkAutoStart = CreateOption(pad, y, "开机自动启动", "登录后自动进入托盘，不弹 UAC");
            chkAutoStart.CheckedChanged += new EventHandler(ChkAutoStart_CheckedChanged);
            y = 632;
            chkCloseToTray = CreateOption(pad, y, "点关闭时隐藏到托盘", "关掉则点 ✕ 直接退出");
            chkCloseToTray.CheckedChanged += delegate
            {
                config.CloseToTray = chkCloseToTray.Checked;
                SaveConfig();
            };

            // ---- 操作按钮 ----
            y = 672;
            btnSave = new MaterialButton();
            btnSave.Text = "保存配置";
            btnSave.Size = new Size(104, 44);
            btnSave.Location = new Point(pad, y);
            ((MaterialButton)btnSave).Radius = 22;
            ((MaterialButton)btnSave).FillColor = cardColor;
            ((MaterialButton)btnSave).BorderColor = borderColor;
            btnSave.ForeColor = accentColor;
            btnSave.Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold);
            btnSave.Click += new EventHandler(BtnSave_Click);
            this.Controls.Add(btnSave);

            btnApply = new MaterialButton();
            btnApply.Text = "执行切换";
            btnApply.Size = new Size(168, 44);
            btnApply.Location = new Point(pad + 116, y);
            ((MaterialButton)btnApply).Radius = 22;
            ((MaterialButton)btnApply).FillColor = accentColor;
            ((MaterialButton)btnApply).BorderColor = accentColor;
            btnApply.ForeColor = Color.White;
            btnApply.Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Bold);
            btnApply.Click += new EventHandler(BtnApply_Click);
            this.Controls.Add(btnApply);

            btnUndo = new MaterialButton();
            btnUndo.Text = "撤销上次";
            btnUndo.Size = new Size(104, 44);
            btnUndo.Location = new Point(pad + 296, y);
            ((MaterialButton)btnUndo).Radius = 22;
            ((MaterialButton)btnUndo).FillColor = cardColor;
            ((MaterialButton)btnUndo).BorderColor = borderColor;
            btnUndo.ForeColor = subTextColor;
            btnUndo.Font = new Font("Microsoft YaHei UI", 10F);
            btnUndo.Enabled = false;
            btnUndo.Click += new EventHandler(BtnUndo_Click);
            this.Controls.Add(btnUndo);

            // ---- 状态与提示 ----
            lblStatus = new Label();
            lblStatus.Text = "就绪。执行切换时会自动保存当前模式配置。";
            lblStatus.ForeColor = subTextColor;
            lblStatus.Font = subFont;
            lblStatus.Size = new Size(contentW, 32);
            lblStatus.Location = new Point(pad, y + 56);
            this.Controls.Add(lblStatus);

            lblHotkeyInfo = new Label();
            lblHotkeyInfo.Text = "热键 Ctrl+Alt+1/2 线路 · 3 DHCP · 4 离线(留局域网) · 5 彻底断网。点 ✕ 隐藏到托盘。";
            lblHotkeyInfo.ForeColor = Color.FromArgb(128, 134, 139);
            lblHotkeyInfo.Font = new Font("Microsoft YaHei UI", 8.5F);
            lblHotkeyInfo.Size = new Size(contentW, 20);
            lblHotkeyInfo.Location = new Point(pad, y + 90);
            this.Controls.Add(lblHotkeyInfo);

            Label lblVersion = new Label();
            lblVersion.Text = "v2.4.0";
            lblVersion.ForeColor = Color.FromArgb(154, 160, 166);
            lblVersion.Font = new Font("Consolas", 8.5F);
            lblVersion.AutoSize = true;
            lblVersion.Location = new Point(this.Width - pad - 38, y + 90);
            this.Controls.Add(lblVersion);

            InitializeTrayIcon();
        }

        private CheckBox CreateOption(int x, int y, string title, string desc)
        {
            CheckBox chk = new CheckBox();
            chk.Text = title;
            chk.Font = new Font("Microsoft YaHei UI", 10F);
            chk.ForeColor = textColor;
            chk.AutoSize = true;
            chk.Location = new Point(x, y);
            chk.Cursor = Cursors.Hand;
            this.Controls.Add(chk);

            return chk;
        }

        /// <summary>Material 风格输入框：圆角描边面板 + 无边框文本框，聚焦时描边变蓝</summary>
        private TextBox CreateTextField(int x, int y, int w, Font f)
        {
            RoundedPanel panel = new RoundedPanel();
            panel.Location = new Point(x, y);
            panel.Size = new Size(w, 40);
            panel.FillColor = cardColor;
            panel.BorderColor = borderColor;
            panel.Radius = 10;
            this.Controls.Add(panel);

            TextBox txt = new TextBox();
            txt.Location = new Point(12, 9);
            txt.Width = w - 24;
            txt.Font = f;
            txt.BackColor = cardColor;
            txt.ForeColor = textColor;
            txt.BorderStyle = BorderStyle.None;
            txt.Enter += delegate { panel.BorderColor = accentColor; panel.Invalidate(); };
            txt.Leave += delegate { panel.BorderColor = borderColor; panel.Invalidate(); };
            panel.Controls.Add(txt);
            txt.Tag = panel;
            return txt;
        }

        private void InitializeTrayIcon()
        {
            trayMenu = new ContextMenuStrip();
            trayMode1 = new ToolStripMenuItem("模式一", null, async delegate { await SwitchModeAsync(0, true); });
            trayMode2 = new ToolStripMenuItem("模式二", null, async delegate { await SwitchModeAsync(1, true); });
            trayMode3 = new ToolStripMenuItem("DHCP 自动获取", null, async delegate { await SwitchModeAsync(2, true); });
            trayMode4 = new ToolStripMenuItem("离线（保留局域网）", null, async delegate { await SwitchModeAsync(3, true); });
            trayMode5 = new ToolStripMenuItem("彻底断网（禁用网卡）", null, async delegate { await SwitchModeAsync(4, true); });
            trayUndo = new ToolStripMenuItem("撤销上次切换", null, new EventHandler(BtnUndo_Click));
            trayUndo.Enabled = false;
            trayMenu.Items.Add(trayMode1);
            trayMenu.Items.Add(trayMode2);
            trayMenu.Items.Add(trayMode3);
            trayMenu.Items.Add(trayMode4);
            trayMenu.Items.Add(trayMode5);
            trayMenu.Items.Add(trayUndo);
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add("YAML 节点添加与检查", null, delegate { OpenSubscriptionConverter(); });
            trayMenu.Items.Add("显示主界面", null, delegate { ShowMainForm(); });
            trayMenu.Items.Add("彻底退出", null, delegate { ExitApplication(); });

            notifyIcon = new NotifyIcon();
            notifyIcon.Text = "Network Node Controller";
            try { notifyIcon.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { notifyIcon.Icon = SystemIcons.Information; }
            notifyIcon.ContextMenuStrip = trayMenu;
            notifyIcon.Visible = true;
            notifyIcon.DoubleClick += delegate { ShowMainForm(); };
        }

        private void OpenSubscriptionConverter()
        {
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "IPSwitcher");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, "mihomo_openclash.html");
                using (Stream s = typeof(MainForm).Assembly.GetManifestResourceStream("IPSwitcher.assets.mihomo_openclash.html"))
                {
                    if (s == null) { SetStatus("YAML 工具资源缺失", Color.FromArgb(217,48,37)); return; }
                    using (FileStream fs = new FileStream(file, FileMode.Create)) s.CopyTo(fs);
                }
                Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
                SetStatus("已打开 YAML 节点工具（本地离线）", accentColor);
            }
            catch (Exception ex) { SetStatus("打开 YAML 节点工具失败: " + ex.Message, Color.FromArgb(217,48,37)); }
        }

        private void HideToTray()
        {
            this.Hide();
            if (!balloonShown)
            {
                balloonShown = true;
                notifyIcon.ShowBalloonTip(3000, "网络控制器已隐藏",
                    "程序仍在后台运行，Ctrl+Alt+1~5 或托盘右键可切换网关/离线/断网。", ToolTipIcon.Info);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting && e.CloseReason == CloseReason.UserClosing &&
                config != null && config.CloseToTray)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }
            base.OnFormClosing(e);
        }

        private void ShowMainForm()
        {
            this.Show();
            this.WindowState = FormWindowState.Normal;
            this.Activate();
            RefreshCurrentStatus();
        }

        private void ExitApplication()
        {
            exiting = true;
            notifyIcon.Visible = false;
            UnregisterHotKey(this.Handle, HOTKEY_MODE1_ID);
            UnregisterHotKey(this.Handle, HOTKEY_MODE2_ID);
            UnregisterHotKey(this.Handle, HOTKEY_MODE3_ID);
            UnregisterHotKey(this.Handle, HOTKEY_MODE4_ID);
            UnregisterHotKey(this.Handle, HOTKEY_MODE5_ID);
            Application.Exit();
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == WM_HOTKEY)
            {
                int id = m.WParam.ToInt32();
                if (id == HOTKEY_MODE1_ID) { var t = SwitchModeAsync(0, true); }
                else if (id == HOTKEY_MODE2_ID) { var t = SwitchModeAsync(1, true); }
                else if (id == HOTKEY_MODE3_ID) { var t = SwitchModeAsync(2, true); }
                else if (id == HOTKEY_MODE4_ID) { var t = SwitchModeAsync(3, true); }
                else if (id == HOTKEY_MODE5_ID) { var t = SwitchModeAsync(4, true); }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen pen = new Pen(borderColor, 1))
            using (GraphicsPath path = RoundedPanel.RoundedRect(
                new Rectangle(0, 0, this.Width - 1, this.Height - 1), 16))
                e.Graphics.DrawPath(pen, path);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            using (GraphicsPath path = RoundedPanel.RoundedRect(
                new Rectangle(0, 0, this.Width, this.Height), 16))
                this.Region = new Region(path);
        }

        private void AddLabel(string text, int x, int y, Font f)
        {
            Label lbl = new Label();
            lbl.Text = text;
            lbl.Font = f;
            lbl.ForeColor = subTextColor;
            lbl.AutoSize = true;
            lbl.Location = new Point(x + 2, y);
            this.Controls.Add(lbl);
        }

        private ComboBox CreateComboBox(int x, int y, int w, Font f)
        {
            ComboBox cmb = new ComboBox();
            cmb.Location = new Point(x, y);
            cmb.Width = w;
            cmb.Font = f;
            cmb.BackColor = cardColor;
            cmb.ForeColor = textColor;
            cmb.DropDownStyle = ComboBoxStyle.DropDownList;
            cmb.FlatStyle = FlatStyle.Flat;
            cmb.ItemHeight = 26;
            return cmb;
        }

        private void Form_MouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                ReleaseCapture();
                SendMessage(this.Handle, WM_NCLBUTTONDOWN, HT_CAPTION, 0);
            }
        }

        private void SetStatus(string text, Color color)
        {
            lblStatus.Text = string.Format("[{0}] {1}", DateTime.Now.ToString("HH:mm:ss"), text);
            lblStatus.ForeColor = color;
        }

// ---------- 网卡与模式 ----------
private void LoadAdapters()
{
cmbAdapters.Items.Clear();
adapterNames.Clear();
foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
{
if (nic.NetworkInterfaceType!= NetworkInterfaceType.Ethernet &&
nic.NetworkInterfaceType!= NetworkInterfaceType.Wireless80211)
continue;
string desc = nic.Description.ToLower();
if (desc.Contains("virtual") || desc.Contains("vmware") ||
desc.Contains("hyper-v") || desc.Contains("vethernet") ||
desc.Contains("tap") || desc.Contains("vpn"))
continue;
bool up = nic.OperationalStatus == OperationalStatus.Up;
string ip = GetIPv4(nic);
string display = nic.Name + (up? "（已连接": "（未连接") +
(string.IsNullOrEmpty(ip)? "）": " · " + ip + "）");
adapterNames.Add(nic.Name);
cmbAdapters.Items.Add(display);
}
if (adapterNames.Count > 0)
{
int idx = adapterNames.IndexOf(config.LastAdapter);
cmbAdapters.SelectedIndex = idx >= 0? idx: 0;
// 首次使用就落盘默认网卡，热键不再必失败
if (string.IsNullOrEmpty(config.LastAdapter))
{
config.LastAdapter = adapterNames[cmbAdapters.SelectedIndex];
SaveConfig();
}
}
}

private string SelectedAdapter()
{
if (cmbAdapters.SelectedIndex < 0 || cmbAdapters.SelectedIndex >= adapterNames.Count)
return config.LastAdapter;
return adapterNames[cmbAdapters.SelectedIndex];
}

        private void RefreshModeItems()
        {
            modeButtons[0].Text = config.Mode1Name;
            modeButtons[1].Text = config.Mode2Name;
            modeButtons[2].Text = "DHCP";
            modeButtons[3].Text = "离线";
            modeButtons[4].Text = "断网";
            UpdateModeButtons();
            trayMode1.Text = "切换到 " + config.Mode1Name + "（Ctrl+Alt+1）";
            trayMode2.Text = "切换到 " + config.Mode2Name + "（Ctrl+Alt+2）";
            trayMode3.Text = "切换到 DHCP 自动获取（Ctrl+Alt+3）";
            trayMode4.Text = "离线：断外网，保留局域网（Ctrl+Alt+4）";
            trayMode5.Text = "彻底断网：禁用网卡（Ctrl+Alt+5）";
        }

        private void UpdateModeButtons()
        {
            for (int i = 0; i < 5; i++)
            {
                bool sel = i == selectedMode;
                Color selColor = i == 3 ? Color.FromArgb(227, 116, 0)
                    : i == 4 ? Color.FromArgb(217, 48, 37) : accentColor;
                modeButtons[i].FillColor = sel ? selColor : Color.FromArgb(232, 234, 237);
                modeButtons[i].BorderColor = modeButtons[i].FillColor;
                modeButtons[i].ForeColor = sel ? Color.White
                    : i == 3 ? Color.FromArgb(227, 116, 0)
                    : i == 4 ? Color.FromArgb(217, 48, 37) : subTextColor;
                modeButtons[i].Invalidate();
            }
        }

        private void SelectMode(int index)
        {
            selectedMode = index;
            UpdateModeButtons();
            if (index == 0)
            {
                txtName.Text = config.Mode1Name;
                txtIP.Text = config.Mode1IP;
                txtMask.Text = config.Mode1Mask;
                txtGateway.Text = config.Mode1Gateway;
                txtDns.Text = config.Mode1Dns;
                SetInputsEnabled(true);
            }
            else if (index == 1)
            {
                txtName.Text = config.Mode2Name;
                txtIP.Text = config.Mode2IP;
                txtMask.Text = config.Mode2Mask;
                txtGateway.Text = config.Mode2Gateway;
                txtDns.Text = config.Mode2Dns;
                SetInputsEnabled(true);
            }
            else if (index == 2)
            {
                txtName.Text = "DHCP";
                txtIP.Text = "Auto (DHCP)";
                txtMask.Text = "Auto (DHCP)";
                txtGateway.Text = "Auto (DHCP)";
                txtDns.Text = "Auto (DHCP)";
                SetInputsEnabled(false);
            }
            else if (index == 3)
            {
                txtName.Text = "离线（保留局域网）";
                txtIP.Text = "保持当前 IP";
                txtMask.Text = "保持当前掩码";
                txtGateway.Text = "无（断开外网）";
                txtDns.Text = "保持当前 DNS";
                SetInputsEnabled(false);
            }
            else
            {
                txtName.Text = "彻底断网";
                txtIP.Text = "禁用网卡";
                txtMask.Text = "禁用网卡";
                txtGateway.Text = "禁用网卡";
                txtDns.Text = "禁用网卡";
                SetInputsEnabled(false);
            }
        }

private void SetInputsEnabled(bool enabled)
{
            txtName.Enabled = enabled;
            txtIP.Enabled = enabled;
            txtMask.Enabled = enabled;
            txtGateway.Enabled = enabled;
            txtDns.Enabled = enabled;
            btnSave.Enabled = enabled;
            foreach (TextBox t in new TextBox[] { txtName, txtIP, txtMask, txtGateway, txtDns })
            {
                RoundedPanel panel = t.Tag as RoundedPanel;
                if (panel != null)
                {
                    panel.FillColor = enabled ? cardColor : Color.FromArgb(241, 243, 244);
                    t.BackColor = panel.FillColor;
                    panel.Invalidate();
                }
            }
        }

        private string ModeName(int modeIndex)
        {
            if (modeIndex == 0) return config.Mode1Name;
            if (modeIndex == 1) return config.Mode2Name;
            if (modeIndex == 2) return "DHCP 自动获取";
            if (modeIndex == 3) return "离线（保留局域网）";
            return "彻底断网";
        }

        private static string GetIPv4(NetworkInterface nic)
        {
            foreach (UnicastIPAddressInformation addr in nic.GetIPProperties().UnicastAddresses)
                if (addr.Address.AddressFamily == AddressFamily.InterNetwork)
                    return addr.Address.ToString();
            return "";
        }

        private NetSnapshot GetCurrentSnapshot(string adapter)
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.Name != adapter) continue;
                IPInterfaceProperties props = nic.GetIPProperties();
                NetSnapshot snap = new NetSnapshot();
                snap.Adapter = adapter;
                snap.IsEnabled = nic.OperationalStatus != OperationalStatus.Down ||
                    GetIPv4(nic).Length > 0;
                snap.IsDynamicDns = props.IsDynamicDnsEnabled;
                foreach (UnicastIPAddressInformation addr in props.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    snap.IP = addr.Address.ToString();
                    snap.Mask = addr.IPv4Mask != null ? addr.IPv4Mask.ToString() : "";
                    snap.IsDhcp = addr.PrefixOrigin == PrefixOrigin.Dhcp;
                    break;
                }
                foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
                {
                    if (gw.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    snap.Gateway = gw.Address.ToString();
                    break;
                }
                foreach (IPAddress dns in props.DnsAddresses)
                    if (dns.AddressFamily == AddressFamily.InterNetwork)
                        snap.DnsList.Add(dns.ToString());
                return snap;
            }
            return null;
        }

        private int DetectMode(NetSnapshot snap)
        {
            if (snap == null) return -1;
            if (!snap.IsEnabled) return 4;
            if (snap.IsDhcp) return 2;
            if (string.IsNullOrEmpty(snap.Gateway) && !string.IsNullOrEmpty(snap.IP)) return 3;
            if (snap.IP == config.Mode1IP && snap.Gateway == config.Mode1Gateway) return 0;
            if (snap.IP == config.Mode2IP && snap.Gateway == config.Mode2Gateway) return 1;
            return -1;
        }

        private void RefreshCurrentStatus()
        {
            string adapter = SelectedAdapter();
            if (string.IsNullOrEmpty(adapter))
            {
                lblCurrent.Text = "未检测到可用网卡";
                lblCurrentSub.Text = "请检查网线或 Wi-Fi 连接";
                lblCurrentDot.ForeColor = Color.FromArgb(227, 116, 0);
                return;
            }
            NetSnapshot snap = GetCurrentSnapshot(adapter);
            if (snap != null && !snap.IsEnabled)
            {
                lblCurrent.Text = "当前：彻底断网";
                lblCurrentSub.Text = adapter + " · 网卡已禁用，Ctrl+Alt+1/2/3 恢复";
                lblCurrentDot.ForeColor = Color.FromArgb(217, 48, 37);
                trayMode1.Checked = trayMode2.Checked = trayMode3.Checked = trayMode4.Checked = false;
                trayMode5.Checked = true;
                notifyIcon.Text = "网关切换 · 当前 彻底断网（网卡已禁用）";
                return;
            }
            if (snap == null || string.IsNullOrEmpty(snap.IP))
            {
                lblCurrent.Text = adapter + "（无 IPv4 地址）";
                lblCurrentSub.Text = "网卡未获取到地址";
                lblCurrentDot.ForeColor = Color.FromArgb(227, 116, 0);
                return;
            }
            int mode = DetectMode(snap);
            lblCurrent.Text = mode >= 0
                ? "当前：" + ModeName(mode)
                : "当前：自定义配置";
            lblCurrentSub.Text = string.Format("{0} · IP {1} · 网关 {2}",
                adapter, snap.IP,
                string.IsNullOrEmpty(snap.Gateway) ? "无" : snap.Gateway);
            lblCurrentDot.ForeColor = mode >= 0
                ? Color.FromArgb(24, 128, 56)
                : Color.FromArgb(227, 116, 0);

            trayMode1.Checked = mode == 0;
            trayMode2.Checked = mode == 1;
            trayMode3.Checked = mode == 2;
            trayMode4.Checked = mode == 3;
            trayMode5.Checked = mode == 4;
            string tip = "网关切换 · 当前 " + (mode >= 0 ? ModeName(mode) : "自定义") +
                "（" + (string.IsNullOrEmpty(snap.Gateway) ? "无网关" : snap.Gateway) + "）";
            notifyIcon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        private static bool TryParseIPv4(string text, out IPAddress ip)
        {
            ip = null;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string[] parts = text.Trim().Split('.');
            if (parts.Length != 4) return false;
            foreach (string p in parts)
            {
                int v;
                if (!int.TryParse(p, out v) || v < 0 || v > 255 || p.Length != v.ToString().Length)
                    return false;
            }
            return IPAddress.TryParse(text.Trim(), out ip) &&
                   ip.AddressFamily == AddressFamily.InterNetwork;
        }

        private static uint ToUInt(IPAddress ip)
        {
            byte[] b = ip.GetAddressBytes();
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }

        private string ValidateStatic(string ipText, string maskText, string gwText, string dnsText)
        {
            IPAddress ip, mask, gw;
            if (!TryParseIPv4(ipText, out ip)) return "IPv4 地址格式不正确。";
            if (!TryParseIPv4(maskText, out mask)) return "子网掩码格式不正确。";
            if (!TryParseIPv4(gwText, out gw)) return "网关格式不正确。";

            uint m = ToUInt(mask);
            uint inv = ~m;
            if (m == 0 || (inv & (inv + 1)) != 0) return "子网掩码不连续（如 255.255.255.0 才合法）。";

            uint ipU = ToUInt(ip), gwU = ToUInt(gw);
            if ((ipU & m) != (gwU & m)) return "网关与 IP 不在同一网段，切换后将无法上网。";
            if (ipU == gwU) return "IP 不能与网关相同。";
            uint network = ipU & m, broadcast = network | inv;
            if (ipU == network) return "IP 不能是网络地址。";
            if (ipU == broadcast) return "IP 不能是广播地址。";

            if (!string.IsNullOrWhiteSpace(dnsText))
            {
                foreach (string d in dnsText.Split(','))
                {
                    IPAddress dnsIp;
                    if (!TryParseIPv4(d, out dnsIp))
                        return "DNS 格式不正确（多个 DNS 用英文逗号分隔，如 192.168.5.2,223.5.5.5）。";
                }
            }
            return null;
        }

        private void BtnSave_Click(object sender, EventArgs e)
        {
            if (!SaveFromUI()) return;
            SetStatus("配置已保存。", accentColor);
        }

        private bool SaveFromUI()
        {
            int index = selectedMode;
            if (index == 0 || index == 1)
            {
                string error = ValidateStatic(txtIP.Text, txtMask.Text, txtGateway.Text, txtDns.Text);
                if (error != null)
                {
                    MessageBox.Show(error, "配置有误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    SetStatus("保存失败：" + error, Color.FromArgb(217, 48, 37));
                    return false;
                }
                string name = txtName.Text.Trim();
                if (index == 0)
                {
                    config.Mode1Name = name.Length > 0 ? name : "主线路";
                    config.Mode1IP = txtIP.Text.Trim();
                    config.Mode1Mask = txtMask.Text.Trim();
                    config.Mode1Gateway = txtGateway.Text.Trim();
                    config.Mode1Dns = txtDns.Text.Trim();
                }
                else
                {
                    config.Mode2Name = name.Length > 0 ? name : "副线路";
                    config.Mode2IP = txtIP.Text.Trim();
                    config.Mode2Mask = txtMask.Text.Trim();
                    config.Mode2Gateway = txtGateway.Text.Trim();
                    config.Mode2Dns = txtDns.Text.Trim();
                }
            }
            config.LastAdapter = SelectedAdapter();
            config.DisableIPv6 = chkDisableIPv6.Checked;
            config.CloseToTray = chkCloseToTray.Checked;
            SaveConfig();
            RefreshModeItems();
            return true;
        }

        private async void BtnApply_Click(object sender, EventArgs e)
        {
            if (!SaveFromUI()) return;
            await SwitchModeAsync(selectedMode, false);
        }

        private async void BtnUndo_Click(object sender, EventArgs e)
        {
            if (lastSnapshot == null || switching) return;
            NetSnapshot target = lastSnapshot;
            lastSnapshot = null;
            btnUndo.Enabled = false;
            trayUndo.Enabled = false;
            SetStatus("正在撤销，恢复到切换前配置…", Color.FromArgb(227, 116, 0));
            bool ok = await RestoreSnapshotAsync(target);
            RefreshCurrentStatus();
            if (ok) SetStatus("已恢复到切换前配置。", Color.FromArgb(24, 128, 56));
            else SetStatus("撤销失败，请打开网卡设置手动检查。", Color.FromArgb(217, 48, 37));
            Log("UNDO " + (ok ? "OK" : "FAIL") + " adapter=" + target.Adapter);
        }

        private static string Quote(string s)
        {
            return "\"" + (s ?? "").Replace("\"", "") + "\"";
        }

        private async Task<CmdResult> RunCmdAsync(string args, int timeoutMs)
        {
            return await Task.Run(delegate
            {
                CmdResult result = new CmdResult();
                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c " + args);
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.Default;
                psi.StandardErrorEncoding = Encoding.Default;
                using (Process p = Process.Start(psi))
                {
                    Task<string> outTask = p.StandardOutput.ReadToEndAsync();
                    Task<string> errTask = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(timeoutMs))
                    {
                        result.TimedOut = true;
                        try { p.Kill(); } catch { }
                        result.ExitCode = -1;
                        result.Output = "命令超时";
                        return result;
                    }
                    result.ExitCode = p.ExitCode;
                    string output = "";
                    try { output = (outTask.Result + errTask.Result).Trim(); } catch { }
                    result.Output = output;
                    return result;
                }
            });
        }

        private async Task<bool> PingOnceAsync(string gateway)
        {
            return await Task.Run(delegate
            {
                try
                {
                    using (Ping ping = new Ping())
                    {
                        PingReply reply = ping.Send(gateway, 1000);
                        return reply != null && reply.Status == IPStatus.Success;
                    }
                }
                catch { return false; }
            });
        }

        /// <summary>
        /// 网关切换后链路重建/ARP 刷新需要时间，立刻 ping 常假阴性。
        /// 先等 1.5 秒稳定，再每秒重试，最多等 20 秒。
        /// </summary>
        private async Task<bool> WaitGatewayReachableAsync(string gateway, string modeName)
        {
            if (string.IsNullOrEmpty(gateway)) return false;
            SetStatus("已切换到 " + modeName + "，等待网关 " + gateway + " 连通…", Color.FromArgb(227, 116, 0));
            await Task.Delay(1500);
            DateTime deadline = DateTime.Now.AddSeconds(20);
            int waited = 0;
            while (DateTime.Now < deadline)
            {
                if (await PingOnceAsync(gateway)) return true;
                waited++;
                SetStatus("已切换到 " + modeName + "，等待网关连通…（已等 " + waited + " 秒）",
                    Color.FromArgb(227, 116, 0));
                await Task.Delay(1000);
            }
            return false;
        }

        /// <summary>切换模式。silent=true 时用托盘气泡反馈（热键/托盘/命令行触发）</summary>
        private async Task SwitchModeAsync(int modeIndex, bool silent)
        {
            if (switching) return;
            string adapter = SelectedAdapter();
            if (string.IsNullOrEmpty(adapter))
            {
                Notify(silent, "切换失败", "未找到有效网卡。", ToolTipIcon.Warning);
                SetStatus("切换失败：未找到有效网卡。", Color.FromArgb(217, 48, 37));
                return;
            }

            string targetIP = modeIndex == 0 ? config.Mode1IP : config.Mode2IP;
            string targetMask = modeIndex == 0 ? config.Mode1Mask : config.Mode2Mask;
            string targetGW = modeIndex == 0 ? config.Mode1Gateway : config.Mode2Gateway;
            string targetDns = modeIndex == 0 ? config.Mode1Dns : config.Mode2Dns;

            if (modeIndex == 0 || modeIndex == 1)
            {
                string error = ValidateStatic(targetIP, targetMask, targetGW, targetDns);
                if (error != null)
                {
                    Notify(silent, "切换失败", error, ToolTipIcon.Error);
                    SetStatus("切换失败：" + error, Color.FromArgb(217, 48, 37));
                    return;
                }
            }

            switching = true;
            btnApply.Enabled = false;
            btnApply.Text = "切换中…";
            NetSnapshot before = GetCurrentSnapshot(adapter);
            string modeName = ModeName(modeIndex);
            SetStatus("正在切换到 " + modeName + "…", Color.FromArgb(227, 116, 0));
            if (silent)
                notifyIcon.ShowBalloonTip(2000, "正在切换网络", "目标：" + modeName, ToolTipIcon.Info);

            try
            {
                string failStep = null;
                string failDetail = "";

                if (config.DisableIPv6)
                {
                    CmdResult r = await RunCmdAsync(
                        "netsh interface ipv6 set interface " + Quote(adapter) + " admin=disable", 15000);
                    if (!r.Success) { failStep = "禁用 IPv6"; failDetail = r.Output; }
                }

                // 从彻底断网恢复：先启用网卡
                if (failStep == null && modeIndex != 4 && before != null && !before.IsEnabled)
                {
                    CmdResult re = await RunCmdAsync(
                        "netsh interface set interface name=" + Quote(adapter) + " admin=enabled", 20000);
                    if (!re.Success) { failStep = "启用网卡"; failDetail = re.Output; }
                    else await Task.Delay(2000);
                }

                if (failStep == null && modeIndex == 4)
                {
                    // 彻底断网：禁用网卡（局域网一并断开）
                    CmdResult r = await RunCmdAsync(
                        "netsh interface set interface name=" + Quote(adapter) + " admin=disabled", 20000);
                    if (!r.Success) { failStep = "禁用网卡"; failDetail = r.Output; }
                }
                else if (failStep == null && modeIndex == 3)
                {
                    // 离线保留局域网：固定当前 IP/掩码，去掉默认网关
                    NetSnapshot cur = GetCurrentSnapshot(adapter);
                    if (cur == null || string.IsNullOrEmpty(cur.IP) || string.IsNullOrEmpty(cur.Mask))
                    {
                        failStep = "读取当前 IP";
                        failDetail = "网卡当前没有 IPv4 地址，无法保留局域网离线；可改用彻底断网。";
                    }
                    else
                    {
                        CmdResult r = await RunCmdAsync(
                            "netsh interface ipv4 set address name=" + Quote(adapter) +
                            " static " + cur.IP + " " + cur.Mask + " none", 20000);
                        if (!r.Success) { failStep = "去掉网关"; failDetail = r.Output; }
                        else if (cur.DnsList.Count > 0)
                        {
                            await RunCmdAsync("netsh interface ipv4 set dns name=" + Quote(adapter) +
                                " static " + cur.DnsList[0], 20000);
                            if (cur.DnsList.Count > 1)
                                await RunCmdAsync("netsh interface ipv4 add dns name=" + Quote(adapter) +
                                    " " + cur.DnsList[1] + " index=2", 20000);
                        }
                    }
                }
                else if (failStep == null && modeIndex == 2)
                {
                    CmdResult r1 = await RunCmdAsync(
                        "netsh interface ipv4 set address name=" + Quote(adapter) + " source=dhcp", 20000);
                    if (!r1.Success) { failStep = "切换 DHCP 地址"; failDetail = r1.Output; }
                    else
                    {
                        CmdResult r2 = await RunCmdAsync(
                            "netsh interface ipv4 set dns name=" + Quote(adapter) + " source=dhcp", 20000);
                        if (!r2.Success) { failStep = "切换 DHCP DNS"; failDetail = r2.Output; }
                    }
                }
                else if (failStep == null)
                {
                    // 快速路径：IP/掩码不变时只换默认路由（网关）
                    bool fastPath = before != null && !before.IsDhcp &&
                        before.IP == targetIP && before.Mask == targetMask &&
                        !string.IsNullOrEmpty(before.Gateway) && before.Gateway != targetGW;
                    bool addressDone = false;

                    if (fastPath)
                    {
                        await RunCmdAsync("netsh interface ipv4 delete route 0.0.0.0/0 " +
                            Quote(adapter) + " " + before.Gateway, 15000);
                        CmdResult add = await RunCmdAsync(
                            "netsh interface ipv4 add route 0.0.0.0/0 " + Quote(adapter) + " " +
                            targetGW + " metric=1 store=persistent", 15000);
                        addressDone = add.Success;
                        // 快速路径失败则回退到完整重配
                    }
                    if (!addressDone)
                    {
                        CmdResult r = await RunCmdAsync(
                            "netsh interface ipv4 set address name=" + Quote(adapter) +
                            " static " + targetIP + " " + targetMask + " " + targetGW, 20000);
                        if (!r.Success) { failStep = "设置 IP/网关"; failDetail = r.Output; }
                    }

                    if (failStep == null && !string.IsNullOrWhiteSpace(targetDns))
                    {
                        string[] dnsParts = targetDns.Split(',');
                        CmdResult rd = await RunCmdAsync(
                            "netsh interface ipv4 set dns name=" + Quote(adapter) +
                            " static " + dnsParts[0].Trim(), 20000);
                        if (!rd.Success) { failStep = "设置 DNS"; failDetail = rd.Output; }
                        else if (dnsParts.Length > 1 && dnsParts[1].Trim().Length > 0)
                        {
                            await RunCmdAsync(
                                "netsh interface ipv4 add dns name=" + Quote(adapter) +
                                " " + dnsParts[1].Trim() + " index=2", 20000);
                        }
                    }
                }

                if (failStep != null)
                {
                    bool rolled = before != null && await RestoreSnapshotAsync(before);
                    RefreshCurrentStatus();
                    string msg = failStep + "失败" +
                        (string.IsNullOrEmpty(failDetail) ? "" : "：" + FirstLine(failDetail)) +
                        (rolled ? "。已自动回滚到切换前配置。" : "。自动回滚未成功，请手动检查网卡。");
                    Notify(silent, "切换失败", msg, ToolTipIcon.Error);
                    SetStatus("切换失败：" + msg, Color.FromArgb(217, 48, 37));
                    Log("SWITCH FAIL mode=" + modeName + " step=" + failStep + " detail=" + failDetail);
                    return;
                }

                // 回读验证：配置真的生效才算成功
                NetSnapshot after = null;
                bool verified = false;
                for (int i = 0; i < 4 && !verified; i++)
                {
                    await Task.Delay(700);
                    after = GetCurrentSnapshot(adapter);
                    if (after == null) continue;
                    if (modeIndex == 2)
                        verified = after.IsDhcp && !string.IsNullOrEmpty(after.IP);
                    else if (modeIndex == 3)
                        verified = !string.IsNullOrEmpty(after.IP) && string.IsNullOrEmpty(after.Gateway);
                    else if (modeIndex == 4)
                        verified = !after.IsEnabled;
                    else
                        verified = after.IP == targetIP && after.Gateway == targetGW;
                }

                if (!verified)
                {
                    bool rolled = before != null && await RestoreSnapshotAsync(before);
                    RefreshCurrentStatus();
                    string msg = "命令已执行但配置未生效" +
                        (rolled ? "，已自动回滚。" : "，自动回滚未成功，请手动检查网卡。");
                    Notify(silent, "切换未生效", msg, ToolTipIcon.Error);
                    SetStatus("切换未生效：" + msg, Color.FromArgb(217, 48, 37));
                    Log("SWITCH UNVERIFIED mode=" + modeName);
                    return;
                }

                // 网关连通性（ping 不通只警告，不回滚：有些网关不回 ping；离线/断网不 ping）
                string pingGateway = modeIndex == 2 ? after.Gateway : targetGW;
                bool pingOk = modeIndex >= 3 || await WaitGatewayReachableAsync(pingGateway, modeName);

                lastSnapshot = before;
                btnUndo.Enabled = before != null;
                trayUndo.Enabled = before != null;
                config.LastAdapter = adapter;
                SaveConfig();
                LoadAdapters();
                RefreshCurrentStatus();

                if (modeIndex == 3)
                {
                    Notify(silent, "已离线", adapter + " 外网已断开，局域网保留。Ctrl+Alt+1/2/3 恢复。", ToolTipIcon.Info);
                    SetStatus("已离线：外网断开，局域网保留（IP " + after.IP + "）。", Color.FromArgb(24, 128, 56));
                }
                else if (modeIndex == 4)
                {
                    Notify(silent, "已彻底断网", adapter + " 网卡已禁用。Ctrl+Alt+1/2/3 恢复。", ToolTipIcon.Info);
                    SetStatus("已彻底断网：网卡已禁用，Ctrl+Alt+1/2/3 恢复。", Color.FromArgb(24, 128, 56));
                }
                else if (pingOk)
                {
                    Notify(silent, "切换成功", adapter + " 已切换至 " + modeName, ToolTipIcon.Info);
                    SetStatus("切换成功：" + modeName + "（网关 " + pingGateway + " 连通）。", Color.FromArgb(24, 128, 56));
                }
                else
                {
                    Notify(silent, "已切换，网关暂无响应",
                        modeName + " 配置已生效，等待 20 秒网关 " + pingGateway + " 仍无 ping 响应（可能网关禁 ping 或未上线）。",
                        ToolTipIcon.Warning);
                    SetStatus("已切换到 " + modeName + "，等待 20 秒网关仍无 ping 响应（可能禁 ping 或未上线）。", Color.FromArgb(227, 116, 0));
                }
                Log("SWITCH OK mode=" + modeName + " gateway=" + (modeIndex >= 3 ? "none" : pingGateway) + " ping=" + pingOk);
            }
            catch (Exception ex)
            {
                RefreshCurrentStatus();
                Notify(silent, "切换异常", ex.Message, ToolTipIcon.Error);
                SetStatus("切换异常：" + ex.Message, Color.FromArgb(217, 48, 37));
                Log("SWITCH EXCEPTION " + ex.Message);
            }
            finally
            {
                switching = false;
                btnApply.Enabled = true;
                btnApply.Text = "执行切换";
            }
        }

        private async Task<bool> RestoreSnapshotAsync(NetSnapshot snap)
        {
            if (snap == null) return false;
            try
            {
                if (!snap.IsEnabled)
                {
                    CmdResult rd = await RunCmdAsync(
                        "netsh interface set interface name=" + Quote(snap.Adapter) + " admin=disabled", 20000);
                    return rd.Success;
                }
                await RunCmdAsync(
                    "netsh interface set interface name=" + Quote(snap.Adapter) + " admin=enabled", 20000);
                if (snap.IsDhcp)
                {
                    CmdResult r1 = await RunCmdAsync(
                        "netsh interface ipv4 set address name=" + Quote(snap.Adapter) + " source=dhcp", 20000);
                    CmdResult r2 = await RunCmdAsync(
                        "netsh interface ipv4 set dns name=" + Quote(snap.Adapter) + " source=dhcp", 20000);
                    return r1.Success && r2.Success;
                }
                if (string.IsNullOrEmpty(snap.IP) || string.IsNullOrEmpty(snap.Mask))
                    return false;
                string gwPart = string.IsNullOrEmpty(snap.Gateway) ? " none" : " " + snap.Gateway;
                CmdResult r = await RunCmdAsync(
                    "netsh interface ipv4 set address name=" + Quote(snap.Adapter) +
                    " static " + snap.IP + " " + snap.Mask + gwPart, 20000);
                if (!r.Success) return false;
                if (snap.IsDynamicDns || snap.DnsList.Count == 0)
                {
                    await RunCmdAsync("netsh interface ipv4 set dns name=" + Quote(snap.Adapter) + " source=dhcp", 20000);
                }
                else
                {
                    await RunCmdAsync("netsh interface ipv4 set dns name=" + Quote(snap.Adapter) +
                        " static " + snap.DnsList[0], 20000);
                    if (snap.DnsList.Count > 1)
                        await RunCmdAsync("netsh interface ipv4 add dns name=" + Quote(snap.Adapter) +
                            " " + snap.DnsList[1] + " index=2", 20000);
                }
                return true;
            }
            catch { return false; }
        }

        private void Notify(bool silent, string title, string text, ToolTipIcon icon)
        {
            if (silent) notifyIcon.ShowBalloonTip(3500, title, text, icon);
        }

        private static string FirstLine(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string[] lines = s.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return lines.Length > 0 ? lines[0] : "";
        }

        private void Log(string message)
        {
            try
            {
                Directory.CreateDirectory(configDir);
                File.AppendAllText(logPath,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + "\r\n");
            }
            catch { }
        }

        // ---------- 开机自启（计划任务，最高权限，登录不弹 UAC）----------
        private const string AutoStartTaskName = "IPSwitcherAutoStart";

        private async void CheckAutoStartState()
        {
            CmdResult r = await RunCmdAsync(
                "schtasks /query /tn " + Quote(AutoStartTaskName), 10000);
            suppressAutoStartEvent = true;
            chkAutoStart.Checked = r.Success;
            suppressAutoStartEvent = false;
        }

        private async void ChkAutoStart_CheckedChanged(object sender, EventArgs e)
        {
            if (suppressAutoStartEvent) return;
            bool enable = chkAutoStart.Checked;
            string cmd;
            if (enable)
            {
                string tr = "\\\"" + Application.ExecutablePath + "\\\" --tray";
                cmd = "schtasks /create /tn " + Quote(AutoStartTaskName) +
                      " /tr " + Quote(tr) + " /sc onlogon /rl highest /f";
            }
            else
            {
                cmd = "schtasks /delete /tn " + Quote(AutoStartTaskName) + " /f";
            }
            CmdResult r = await RunCmdAsync(cmd, 15000);
            if (r.Success)
            {
                SetStatus(enable ? "已开启开机自动启动（登录后进托盘）。" : "已关闭开机自动启动。", accentColor);
            }
            else
            {
                suppressAutoStartEvent = true;
                chkAutoStart.Checked = !enable;
                suppressAutoStartEvent = false;
                SetStatus("自启设置失败：" + FirstLine(r.Output), Color.FromArgb(217, 48, 37));
            }
        }

        // ---------- 配置读写 ----------
        private void LoadConfig()
        {
            config = new AppConfig();
            string path = configPath;
            if (!File.Exists(path))
            {
                // 迁移 v1 的旧配置（exe 目录或当前目录下的 config.json）
                string legacy1 = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");
                string legacy2 = Path.Combine(Environment.CurrentDirectory, "config.json");
                if (File.Exists(legacy1)) path = legacy1;
                else if (File.Exists(legacy2)) path = legacy2;
                else return;
            }
            try
            {
                string json = File.ReadAllText(path);
                config.Mode1Name = GetJsonValue(json, "Mode1Name", config.Mode1Name);
                config.Mode1IP = GetJsonValue(json, "Mode1IP", config.Mode1IP);
                config.Mode1Mask = GetJsonValue(json, "Mode1Mask", config.Mode1Mask);
                config.Mode1Gateway = GetJsonValue(json, "Mode1Gateway", config.Mode1Gateway);
                config.Mode1Dns = GetJsonValue(json, "Mode1Dns", config.Mode1Gateway);
                config.Mode2Name = GetJsonValue(json, "Mode2Name", config.Mode2Name);
                config.Mode2IP = GetJsonValue(json, "Mode2IP", config.Mode2IP);
                config.Mode2Mask = GetJsonValue(json, "Mode2Mask", config.Mode2Mask);
                config.Mode2Gateway = GetJsonValue(json, "Mode2Gateway", config.Mode2Gateway);
                config.Mode2Dns = GetJsonValue(json, "Mode2Dns", config.Mode2Gateway);
                config.LastAdapter = GetJsonValue(json, "LastAdapter", config.LastAdapter);
                config.DisableIPv6 = GetJsonValue(json, "DisableIPv6", "false") == "true";
                config.CloseToTray = GetJsonValue(json, "CloseToTray", "true") == "true";
                if (config.Mode1Name == "网关 .2") config.Mode1Name = "主线路";
                if (config.Mode2Name == "网关 .7") config.Mode2Name = "副线路";
                if (!config.Mode1Dns.Contains(",")) config.Mode1Dns += ",223.5.5.5";
                if (!config.Mode2Dns.Contains(",")) config.Mode2Dns += ",223.5.5.5";
                if (path != configPath) SaveConfig(); // 迁移到新位置
            }
            catch { }
        }

        private void SaveConfig()
        {
            try
            {
                Directory.CreateDirectory(configDir);
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("{");
                AppendJson(sb, "Mode1Name", config.Mode1Name, true);
                AppendJson(sb, "Mode1IP", config.Mode1IP, true);
                AppendJson(sb, "Mode1Mask", config.Mode1Mask, true);
                AppendJson(sb, "Mode1Gateway", config.Mode1Gateway, true);
                AppendJson(sb, "Mode1Dns", config.Mode1Dns, true);
                AppendJson(sb, "Mode2Name", config.Mode2Name, true);
                AppendJson(sb, "Mode2IP", config.Mode2IP, true);
                AppendJson(sb, "Mode2Mask", config.Mode2Mask, true);
                AppendJson(sb, "Mode2Gateway", config.Mode2Gateway, true);
                AppendJson(sb, "Mode2Dns", config.Mode2Dns, true);
                AppendJson(sb, "LastAdapter", config.LastAdapter, true);
                AppendJson(sb, "DisableIPv6", config.DisableIPv6 ? "true" : "false", true);
                AppendJson(sb, "CloseToTray", config.CloseToTray ? "true" : "false", false);
                sb.AppendLine("}");
                // 先写临时文件再替换，避免写一半损坏
                string tmp = configPath + ".tmp";
                File.WriteAllText(tmp, sb.ToString());
                if (File.Exists(configPath)) File.Replace(tmp, configPath, null);
                else File.Move(tmp, configPath);
            }
            catch { }
        }

        private static void AppendJson(StringBuilder sb, string key, string value, bool comma)
        {
            sb.AppendLine("  \"" + key + "\": \"" + JsonEscape(value ?? "") + "\"" + (comma ? "," : ""));
        }

        private static string JsonEscape(string s)
        {
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"")
                    .Replace("\r", "\\r").Replace("\n", "\\n");
        }

        private static string JsonUnescape(string s)
        {
            return s.Replace("\\n", "\n").Replace("\\r", "\r")
                    .Replace("\\\"", "\"").Replace("\\\\", "\\");
        }

        private string GetJsonValue(string json, string key, string defaultValue)
        {
            string pattern = "\"" + key + "\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"";
            Match match = Regex.Match(json, pattern);
            return match.Success ? JsonUnescape(match.Groups[1].Value) : defaultValue;
        }
    }

    /// <summary>Material 风格圆角面板（卡片/输入框/分段容器）</summary>
    public class RoundedPanel : Panel
    {
        public Color FillColor = Color.White;
        public Color BorderColor = Color.FromArgb(218, 220, 224);
        public int Radius = 12;

        public RoundedPanel()
        {
            this.DoubleBuffered = true;
            this.BackColor = Color.Transparent;
        }

        public static GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            GraphicsPath path = new GraphicsPath();
            int d = radius * 2;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, this.Width - 1, this.Height - 1);
            using (GraphicsPath path = RoundedRect(r, Radius))
            {
                using (SolidBrush brush = new SolidBrush(FillColor))
                    e.Graphics.FillPath(brush, path);
                using (Pen pen = new Pen(BorderColor, 1))
                    e.Graphics.DrawPath(pen, path);
            }
            base.OnPaint(e);
        }
    }

    /// <summary>Material 风格圆角按钮</summary>
    public class MaterialButton : Button
    {
        public int IconKind = -1; // 0主线路 1副线路 2DHCP 3离线 4断网
        public Color FillColor = Color.White;
        public Color BorderColor = Color.FromArgb(218, 220, 224);
        public int Radius = 10;
        private bool hover;

        public MaterialButton()
        {
            this.FlatStyle = FlatStyle.Flat;
            this.FlatAppearance.BorderSize = 0;
            this.Cursor = Cursors.Hand;
            this.DoubleBuffered = true;
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            if (this.Parent != null)
                e.Graphics.Clear(this.Parent.BackColor == Color.Transparent
                    ? Color.FromArgb(248, 249, 250) : this.Parent.BackColor);

            Color fill = FillColor;
            if (!this.Enabled) fill = Color.FromArgb(241, 243, 244);
            else if (hover) fill = ControlPaint.Dark(FillColor, 0.04f);

            Rectangle r = new Rectangle(0, 0, this.Width - 1, this.Height - 1);
            using (GraphicsPath path = RoundedPanel.RoundedRect(r, Radius))
            {
                using (SolidBrush brush = new SolidBrush(fill))
                    e.Graphics.FillPath(brush, path);
                using (Pen pen = new Pen(this.Enabled ? BorderColor : Color.FromArgb(218, 220, 224), 1))
                    e.Graphics.DrawPath(pen, path);
            }
            Color text = this.Enabled ? this.ForeColor : Color.FromArgb(154, 160, 166);
            if (IconKind >= 0)
            {
                SizeF ts = e.Graphics.MeasureString(this.Text, this.Font);
                int cx = (int)((this.Width - ts.Width - 24) / 2) + 8;
                int cy = this.Height / 2;
                DrawModeIcon(e.Graphics, IconKind, cx, cy, text);
                Rectangle tr = new Rectangle(r.X + 22, r.Y, r.Width - 22, r.Height);
                TextRenderer.DrawText(e.Graphics, this.Text, this.Font, tr, text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            else
            {
                TextRenderer.DrawText(e.Graphics, this.Text, this.Font, r, text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }

        /// <summary>Material 风格线条图标（矢量绘制，任意缩放清晰）</summary>
        private static void DrawModeIcon(Graphics g, int kind, int cx, int cy, Color c)
        {
            using (Pen pen = new Pen(c, 1.8f))
            using (SolidBrush brush = new SolidBrush(c))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                if (kind == 0) // 主线路：房子
                {
                    g.DrawLines(pen, new Point[] {
                        new Point(cx - 7, cy + 1), new Point(cx, cy - 7), new Point(cx + 7, cy + 1) });
                    g.DrawLines(pen, new Point[] {
                        new Point(cx - 5, cy - 1), new Point(cx - 5, cy + 7),
                        new Point(cx + 5, cy + 7), new Point(cx + 5, cy - 1) });
                }
                else if (kind == 1) // 副线路：双向箭头
                {
                    g.DrawLine(pen, cx - 7, cy - 3, cx + 5, cy - 3);
                    g.DrawLines(pen, new Point[] {
                        new Point(cx + 2, cy - 6), new Point(cx + 6, cy - 3), new Point(cx + 2, cy) });
                    g.DrawLine(pen, cx + 7, cy + 4, cx - 5, cy + 4);
                    g.DrawLines(pen, new Point[] {
                        new Point(cx - 2, cy + 1), new Point(cx - 6, cy + 4), new Point(cx - 2, cy + 7) });
                }
                else if (kind == 2) // DHCP：循环箭头
                {
                    g.DrawArc(pen, cx - 7, cy - 7, 14, 14, -60, 300);
                    g.FillPolygon(brush, new Point[] {
                        new Point(cx + 8, cy - 8), new Point(cx + 3, cy - 7), new Point(cx + 7, cy - 3) });
                }
                else if (kind == 3) // 离线：Wi-Fi 关闭
                {
                    g.DrawArc(pen, cx - 8, cy - 8, 16, 16, 200, 140);
                    g.DrawArc(pen, cx - 5, cy - 5, 10, 10, 200, 140);
                    g.FillEllipse(brush, cx - 1.5f, cy + 3.5f, 3, 3);
                    g.DrawLine(pen, cx - 8, cy + 8, cx + 8, cy - 8);
                }
                else // 断网：禁止符号
                {
                    g.DrawEllipse(pen, cx - 7, cy - 7, 14, 14);
                    g.DrawLine(pen, cx - 5, cy + 5, cx + 5, cy - 5);
                }
            }
        }
    }
}
