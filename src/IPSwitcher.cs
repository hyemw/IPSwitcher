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
//   · 命令行：IPSwitcher.exe --tray / --mode 1|2|3（可做桌面快捷方式）
//  v2.5.0 新增：
//   · 叠加 IP：主 IP 保留，再绑一个副 IP（刷机/调试旁路由不用切来切去），可删除，操作后回读验证
//   · 旁路网关：一键开/关 Windows IP 转发 + 防火墙放行，别的设备网关填本机 IP 即可；
//     只做转发层，代理由用户自己的 Clash TUN 接管；关时恢复开启前的原值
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
using Microsoft.Win32;
using System.Text;
using System.Linq;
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
        public string ExtraIP { get; set; }
        public string NodeRoute { get; set; }
        public string ExtraMask { get; set; }
        // 旁路网关开启前的原值（关闭时恢复；空字符串=未记录/注册表原本无此值）
        public string GatewayOrigRouter { get; set; }
        public string GatewayOrigForwarding { get; set; }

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
            ExtraIP = "192.168.1.2";
            ExtraMask = "255.255.255.0";
            GatewayOrigRouter = "";
            GatewayOrigForwarding = "";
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
        private Button btnApply;
        private Button btnSave;
        private Button btnUndo;
        private Button btnClose;
        private Label lblTitle;
        private Label lblCurrent;
        private Label lblStatus;
        private Label lblHotkeyInfo;
        private TextBox txtExtraIP;
        private TextBox txtExtraIP2;
        private TextBox txtNodeRoute;
        private TextBox txtExtraMask;
        private Button btnAddExtraIP;
        private Button btnDelExtraIP;
        private Label lblExtraStatus;
        private Button btnGatewayToggle;
        private Label lblGatewayStatus;
        private bool extraBusy;
        private bool gatewayBusy;
        private bool gatewayOn;

        private NotifyIcon notifyIcon;
        private ContextMenuStrip trayMenu;
        private ToolStripMenuItem trayMode1, trayMode2, trayMode3, trayUndo;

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
            txtExtraIP.Text = config.ExtraIP;
            txtNodeRoute.Text = config.NodeRoute ?? "";
            txtExtraMask.Text = config.ExtraMask;
            RefreshCurrentStatus();
            RefreshExtraIpStatus();
            RefreshGatewayStatusAsync();
            CheckAutoStartState();

            // 全局热键 Ctrl+Alt+1/2/3，注册失败要明确告诉用户
            List<string> failed = new List<string>();
            if (!RegisterHotKey(this.Handle, HOTKEY_MODE1_ID, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (int)Keys.D1))
                failed.Add("Ctrl+Alt+1");
            if (!RegisterHotKey(this.Handle, HOTKEY_MODE2_ID, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (int)Keys.D2))
                failed.Add("Ctrl+Alt+2");
            if (!RegisterHotKey(this.Handle, HOTKEY_MODE3_ID, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (int)Keys.D3))
                failed.Add("Ctrl+Alt+3");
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

            // 命令行参数：--tray 静默进托盘；--mode 1|2|3 启动即切换
            bool startTray = false;
            int startMode = -1;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--tray") startTray = true;
                if (args[i] == "--mode" && i + 1 < args.Length)
                {
                    int m;
                    if (int.TryParse(args[i + 1], out m) && m >= 1 && m <= 3) startMode = m - 1;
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
            this.Size = new Size(460, 920);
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
            lblTitle = new Label();
            lblTitle.Text = "网关切换";
            lblTitle.Font = titleFont;
            lblTitle.ForeColor = textColor;
            lblTitle.AutoSize = true;
            lblTitle.Location = new Point(pad, 22);
            lblTitle.MouseDown += new MouseEventHandler(Form_MouseDown);
            this.Controls.Add(lblTitle);

            Label lblSub = new Label();
            lblSub.Text = "Network Node Controller";
            lblSub.Font = subFont;
            lblSub.ForeColor = subTextColor;
            lblSub.AutoSize = true;
            lblSub.Location = new Point(pad + 2, 62);
            this.Controls.Add(lblSub);

            btnClose = new MaterialButton();
            btnClose.Text = "✕";
            btnClose.Font = new Font("Segoe UI", 11F);
            btnClose.Size = new Size(36, 36);
            btnClose.Location = new Point(this.Width - pad - 36, 24);
            ((MaterialButton)btnClose).FillColor = bgColor;
            ((MaterialButton)btnClose).BorderColor = bgColor;
            btnClose.ForeColor = subTextColor;
            btnClose.Click += new EventHandler(delegate { HideToTray(); });
            this.Controls.Add(btnClose);

            MaterialButton btnSub = new MaterialButton();
            btnSub.Text = "YAML 节点工具";
            btnSub.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);
            btnSub.Size = new Size(92, 36);
            btnSub.Location = new Point(this.Width - pad - 136, 24);
            btnSub.FillColor = cardColor;
            btnSub.BorderColor = borderColor;
            btnSub.ForeColor = accentColor;
            btnSub.Click += delegate { OpenSubscriptionConverter(); };
            this.Controls.Add(btnSub);

            // ---- 当前状态卡片 ----
            RoundedPanel statusCard = new RoundedPanel();
            statusCard.Location = new Point(pad, 86);
            statusCard.Size = new Size(contentW, 62);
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

            // ---- 网卡 ----
            int y = 160;
            AddLabel("目标网卡", pad, y, labelFont);
            cmbAdapters = CreateComboBox(pad, y + 22, contentW, nameFont);
            cmbAdapters.SelectedIndexChanged += delegate { RefreshCurrentStatus(); RefreshExtraIpStatus(); RefreshGatewayStatusAsync(); };
            this.Controls.Add(cmbAdapters);

            // ---- 模式分段选择 ----
            y = 226;
            RoundedPanel seg = new RoundedPanel();
            seg.Location = new Point(pad, y);
            seg.Size = new Size(contentW, 44);
            seg.FillColor = Color.FromArgb(232, 234, 237);
            seg.BorderColor = Color.FromArgb(232, 234, 237);
            seg.Radius = 22;
            this.Controls.Add(seg);

            modeButtons = new MaterialButton[3];
            int segW = (contentW - 8) / 3;
            for (int i = 0; i < 3; i++)
            {
                int idx = i;
                MaterialButton b = new MaterialButton();
                b.Size = new Size(segW, 36);
                b.Location = new Point(4 + i * segW, 4);
                b.Radius = 18;
                b.Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold);
                b.Click += delegate { SelectMode(idx); };
                modeButtons[i] = b;
                seg.Controls.Add(b);
            }

            // ---- 输入字段 ----
            y = 282;
            AddLabel("模式名称", pad, y, labelFont);
            txtName = CreateTextField(pad, y + 22, contentW, nameFont);

            int halfW = (contentW - 12) / 2;
            y = 350;
            AddLabel("IPv4 地址", pad, y, labelFont);
            txtIP = CreateTextField(pad, y + 22, halfW, inputFont);
            AddLabel("子网掩码", pad + halfW + 12, y, labelFont);
            txtMask = CreateTextField(pad + halfW + 12, y + 22, halfW, inputFont);

            y = 418;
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
            y = 484;
            chkDisableIPv6 = CreateOption(pad, y, "切换时禁用 IPv6", "防止流量绕过所选网关");
            y = 514;
            chkAutoStart = CreateOption(pad, y, "开机自动启动", "登录后自动进入托盘，不弹 UAC");
            chkAutoStart.CheckedChanged += new EventHandler(ChkAutoStart_CheckedChanged);

            // ---- 叠加 IP（v2.5.0：主 IP 保留，再绑一个副 IP）----
            y = 546;
            AddLabel("叠加 IP（主 IP 不动，再加一个副 IP，刷机/调试旁路由用）", pad, y, labelFont);
            txtExtraIP = CreateTextField(pad, y + 22, 150, inputFont);
            txtExtraMask = CreateTextField(pad + 162, y + 22, 110, inputFont);
            btnAddExtraIP = new MaterialButton();
            btnAddExtraIP.Text = "添加副 IP";
            btnAddExtraIP.Size = new Size(128, 40);
            btnAddExtraIP.Location = new Point(pad + 284, y + 22);
            ((MaterialButton)btnAddExtraIP).FillColor = accentColor;
            ((MaterialButton)btnAddExtraIP).BorderColor = accentColor;
            btnAddExtraIP.ForeColor = Color.White;
            btnAddExtraIP.Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold);
            btnAddExtraIP.Click += new EventHandler(BtnAddExtraIP_Click);
            this.Controls.Add(btnAddExtraIP);
            btnDelExtraIP = new MaterialButton();
            btnDelExtraIP.Text = "删除副 IP";
            btnDelExtraIP.Size = new Size(128, 36);
            btnDelExtraIP.Location = new Point(pad + 284, y + 70);
            ((MaterialButton)btnDelExtraIP).FillColor = cardColor;
            ((MaterialButton)btnDelExtraIP).BorderColor = borderColor;
            btnDelExtraIP.ForeColor = subTextColor;
            btnDelExtraIP.Font = new Font("Microsoft YaHei UI", 10F);
            btnDelExtraIP.Click += new EventHandler(BtnDelExtraIP_Click);
            this.Controls.Add(btnDelExtraIP);
            lblExtraStatus = new Label();
            lblExtraStatus.Text = "当前地址读取中…";
            lblExtraStatus.Font = subFont;
            lblExtraStatus.ForeColor = subTextColor;
            lblExtraStatus.Size = new Size(110, 40);
            txtExtraIP2 = CreateTextField(pad, y + 68, 150, inputFont);
            txtExtraIP2.Text = "192.168.52.5";
            lblExtraStatus.Location = new Point(pad + 162, y + 68);
            this.Controls.Add(lblExtraStatus);

            // ---- 旁路网关（v2.5.0：只做转发层，代理靠 Clash TUN）----
            y = 664;
            AddLabel("旁路网关：填节点域名/IP；建议有线网卡+Clash TUN，无线可能断网", pad, y, labelFont);
            btnGatewayToggle = new MaterialButton();
            btnGatewayToggle.Text = "开启旁路网关";
            btnGatewayToggle.Size = new Size(150, 40);
            txtNodeRoute = CreateTextField(pad, y + 22, contentW, inputFont);
            txtNodeRoute.Text = "";
            btnGatewayToggle.Location = new Point(pad, y + 66);
            ((MaterialButton)btnGatewayToggle).FillColor = cardColor;
            ((MaterialButton)btnGatewayToggle).BorderColor = borderColor;
            btnGatewayToggle.ForeColor = accentColor;
            btnGatewayToggle.Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold);
            btnGatewayToggle.Click += new EventHandler(BtnGatewayToggle_Click);
            this.Controls.Add(btnGatewayToggle);
            lblGatewayStatus = new Label();
            lblGatewayStatus.Text = "状态读取中…";
            lblGatewayStatus.Font = subFont;
            lblGatewayStatus.ForeColor = subTextColor;
            lblGatewayStatus.Size = new Size(contentW - 162, 40);
            lblGatewayStatus.Location = new Point(pad + 162, y + 68);
            this.Controls.Add(lblGatewayStatus);

            // ---- 操作按钮 ----
            y = 786;
            btnSave = new MaterialButton();
            btnSave.Text = "保存配置";
            btnSave.Size = new Size(104, 44);
            btnSave.Location = new Point(pad, y);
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
            lblHotkeyInfo.Text = "热键 Ctrl+Alt+1 / 2 / 3(DHCP)，托盘右键也可切换。点 ✕ 隐藏到托盘。";
            lblHotkeyInfo.ForeColor = Color.FromArgb(128, 134, 139);
            lblHotkeyInfo.Font = new Font("Microsoft YaHei UI", 8.5F);
            lblHotkeyInfo.Size = new Size(contentW, 20);
            lblHotkeyInfo.Location = new Point(pad, y + 90);
            this.Controls.Add(lblHotkeyInfo);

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

            Label d = new Label();
            d.Text = desc;
            d.Font = new Font("Microsoft YaHei UI", 9F);
            d.ForeColor = subTextColor;
            d.AutoSize = true;
            d.Location = new Point(x + 170, y + 2);
            this.Controls.Add(d);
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
            trayUndo = new ToolStripMenuItem("撤销上次切换", null, new EventHandler(BtnUndo_Click));
            trayUndo.Enabled = false;
            trayMenu.Items.Add(trayMode1);
            trayMenu.Items.Add(trayMode2);
            trayMenu.Items.Add(trayMode3);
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
                    "程序仍在后台运行，Ctrl+Alt+1/2/3 或托盘右键可切换网关。", ToolTipIcon.Info);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting && e.CloseReason == CloseReason.UserClosing)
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
            modeButtons[2].Text = "DHCP 自动";
            UpdateModeButtons();
            trayMode1.Text = "切换到 " + config.Mode1Name + "（Ctrl+Alt+1）";
            trayMode2.Text = "切换到 " + config.Mode2Name + "（Ctrl+Alt+2）";
            trayMode3.Text = "切换到 DHCP 自动获取（Ctrl+Alt+3）";
        }

        private void UpdateModeButtons()
        {
            for (int i = 0; i < 3; i++)
            {
                bool sel = i == selectedMode;
                modeButtons[i].FillColor = sel ? accentColor : Color.FromArgb(232, 234, 237);
                modeButtons[i].BorderColor = modeButtons[i].FillColor;
                modeButtons[i].ForeColor = sel ? Color.White : subTextColor;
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
            else
            {
                txtName.Text = "DHCP";
                txtIP.Text = "Auto (DHCP)";
                txtMask.Text = "Auto (DHCP)";
                txtGateway.Text = "Auto (DHCP)";
                txtDns.Text = "Auto (DHCP)";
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
            return "DHCP 自动获取";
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
            if (snap.IsDhcp) return 2;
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
            string tip = "网关切换 · 当前 " + (mode >= 0 ? ModeName(mode) : "自定义") +
                "（" + (string.IsNullOrEmpty(snap.Gateway) ? "无网关" : snap.Gateway) + "）";
            notifyIcon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            RefreshExtraIpStatus();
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

            if (modeIndex != 2)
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

                if (failStep == null && modeIndex == 2)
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

                // 网关连通性（ping 不通只警告，不回滚：有些网关不回 ping）
                string pingGateway = modeIndex == 2 ? after.Gateway : targetGW;
                bool pingOk = await WaitGatewayReachableAsync(pingGateway, modeName);

                lastSnapshot = before;
                btnUndo.Enabled = before != null;
                trayUndo.Enabled = before != null;
                config.LastAdapter = adapter;
                SaveConfig();
                LoadAdapters();
                RefreshCurrentStatus();

                if (pingOk)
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
                Log("SWITCH OK mode=" + modeName + " gateway=" + pingGateway + " ping=" + pingOk);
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


        // ---------- 叠加 IP（v2.5.0）----------
        private List<string> GetAdapterIPv4List(string adapter)
        {
            List<string> list = new List<string>();
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.Name != adapter) continue;
                foreach (UnicastIPAddressInformation addr in nic.GetIPProperties().UnicastAddresses)
                    if (addr.Address.AddressFamily == AddressFamily.InterNetwork)
                        list.Add(addr.Address.ToString());
                break;
            }
            return list;
        }

        private void RefreshExtraIpStatus()
        {
            if (lblExtraStatus == null) return;
            string adapter = SelectedAdapter();
            if (string.IsNullOrEmpty(adapter)) { lblExtraStatus.Text = "未检测到可用网卡"; return; }
            List<string> list = GetAdapterIPv4List(adapter);
            lblExtraStatus.Text = list.Count == 0
                ? "当前地址：无"
                : "当前地址：" + string.Join("、", list.ToArray()) +
                  (list.Count > 1 ? "（已叠加）" : "");
        }

        private string ValidateExtraIP(string ipText, string maskText)
        {
            IPAddress ip, mask;
            if (!TryParseIPv4(ipText, out ip)) return "副 IP 格式不正确。";
            if (!TryParseIPv4(maskText, out mask)) return "副 IP 掩码格式不正确。";
            uint m = ToUInt(mask);
            uint inv = ~m;
            if (m == 0 || (inv & (inv + 1)) != 0) return "副 IP 掩码不连续（如 255.255.255.0 才合法）。";
            uint ipU = ToUInt(ip);
            if (ipU == (ipU & m)) return "副 IP 不能是网络地址。";
            if (ipU == ((ipU & m) | inv)) return "副 IP 不能是广播地址。";
            return null;
        }

        private async void BtnAddExtraIP_Click(object sender, EventArgs e)
        {
            if (extraBusy) return;
            string adapter = SelectedAdapter();
            string ip = txtExtraIP.Text.Trim();
            string mask = txtExtraMask.Text.Trim();
            if (string.IsNullOrEmpty(adapter)) { SetStatus("添加副 IP 失败：未找到有效网卡。", Color.FromArgb(217, 48, 37)); return; }
            string error = ValidateExtraIP(ip, mask);
            if (error != null) { SetStatus("添加副 IP 失败：" + error, Color.FromArgb(217, 48, 37)); return; }
            if (GetAdapterIPv4List(adapter).Contains(ip))
            {
                RefreshExtraIpStatus();
                SetStatus("副 IP " + ip + " 已在网卡上，不用重复添加。", accentColor);
                return;
            }
            extraBusy = true;
            btnAddExtraIP.Enabled = false; btnDelExtraIP.Enabled = false;
            SetStatus("正在添加副 IP " + ip + "（主 IP 不动）…", Color.FromArgb(227, 116, 0));
            try
            {
                CmdResult r = await RunCmdAsync(
                    "netsh interface ipv4 add address name=" + Quote(adapter) +
                    " address=" + ip + " mask=" + mask, 20000);
                // 回读验证：地址列表里真有副 IP 才算成功
                bool verified = false;
                for (int i = 0; i < 4 && !verified; i++)
                {
                    await Task.Delay(700);
                    verified = GetAdapterIPv4List(adapter).Contains(ip);
                }
                RefreshExtraIpStatus();
                string ip2 = txtExtraIP2.Text.Trim();
                if (!string.IsNullOrEmpty(ip2) && ValidateExtraIP(ip2, mask) == null &&
                    !GetAdapterIPv4List(adapter).Contains(ip2))
                    await RunCmdAsync("netsh interface ipv4 add address name=" + Quote(adapter) +
                        " address=" + ip2 + " mask=" + mask, 20000);
                if (verified)
                {
                    config.ExtraIP = ip; config.ExtraMask = mask; SaveConfig();
                    SetStatus("副 IP " + ip + " 添加成功，主 IP 保留，两个网段同时通。", Color.FromArgb(24, 128, 56));
                    Log("EXTRA-IP ADD OK adapter=" + adapter + " ip=" + ip);
                }
                else
                {
                    SetStatus("添加副 IP 未生效" + (string.IsNullOrEmpty(r.Output) ? "" : "：" + FirstLine(r.Output)),
                        Color.FromArgb(217, 48, 37));
                    Log("EXTRA-IP ADD FAIL adapter=" + adapter + " ip=" + ip + " detail=" + r.Output);
                }
            }
            finally { extraBusy = false; btnAddExtraIP.Enabled = true; btnDelExtraIP.Enabled = true; }
        }

        private async void BtnDelExtraIP_Click(object sender, EventArgs e)
        {
            if (extraBusy) return;
            string adapter = SelectedAdapter();
            string ip = txtExtraIP.Text.Trim();
            if (string.IsNullOrEmpty(adapter)) { SetStatus("删除副 IP 失败：未找到有效网卡。", Color.FromArgb(217, 48, 37)); return; }
            IPAddress parsed;
            if (!TryParseIPv4(ip, out parsed)) { SetStatus("删除副 IP 失败：副 IP 格式不正确。", Color.FromArgb(217, 48, 37)); return; }
            List<string> list = GetAdapterIPv4List(adapter);
            if (!list.Contains(ip))
            {
                RefreshExtraIpStatus();
                SetStatus("网卡上没有 " + ip + "，不用删。", accentColor);
                return;
            }
            NetSnapshot snap = GetCurrentSnapshot(adapter);
            if (list.Count <= 1 || (snap != null && snap.IP == ip))
            {
                SetStatus("不能删 " + ip + "：这是主 IP。副 IP 输入框请填要删的那个副地址。", Color.FromArgb(217, 48, 37));
                return;
            }
            extraBusy = true;
            btnAddExtraIP.Enabled = false; btnDelExtraIP.Enabled = false;
            SetStatus("正在删除副 IP " + ip + "…", Color.FromArgb(227, 116, 0));
            try
            {
                CmdResult r = await RunCmdAsync(
                    "netsh interface ipv4 delete address name=" + Quote(adapter) +
                    " address=" + ip, 20000);
                bool verified = false;
                for (int i = 0; i < 4 && !verified; i++)
                {
                    await Task.Delay(700);
                    verified = !GetAdapterIPv4List(adapter).Contains(ip);
                }
                RefreshExtraIpStatus();
                if (verified)
                {
                    SetStatus("副 IP " + ip + " 已删除。", Color.FromArgb(24, 128, 56));
                    Log("EXTRA-IP DEL OK adapter=" + adapter + " ip=" + ip);
                }
                else
                {
                    SetStatus("删除副 IP 未生效" + (string.IsNullOrEmpty(r.Output) ? "" : "：" + FirstLine(r.Output)),
                        Color.FromArgb(217, 48, 37));
                    Log("EXTRA-IP DEL FAIL adapter=" + adapter + " ip=" + ip + " detail=" + r.Output);
                }
            }
            finally { extraBusy = false; btnAddExtraIP.Enabled = true; btnDelExtraIP.Enabled = true; }
        }

        // ---------- 旁路网关（v2.5.0，自研实现：注册表 IPEnableRouter + 接口转发 + 防火墙放行）----------
        private const string GatewayFwRuleIn = "IPSwitcher-Gateway-Forward-In";
        private const string GatewayFwRuleOut = "IPSwitcher-Gateway-Forward-Out";
        private const string TcpipParamsKey = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters";

        private static int? ReadIpEnableRouter()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(TcpipParamsKey, false))
                {
                    if (key == null) return null;
                    object v = key.GetValue("IPEnableRouter");
                    if (v == null) return null;
                    return Convert.ToInt32(v);
                }
            }
            catch { return null; }
        }

        private static bool WriteIpEnableRouter(int? value)
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(TcpipParamsKey, true))
                {
                    if (key == null) return false;
                    if (value.HasValue) key.SetValue("IPEnableRouter", value.Value, RegistryValueKind.DWord);
                    else key.DeleteValue("IPEnableRouter", false);
                    return true;
                }
            }
            catch { return false; }
        }

        private async Task<string> ReadForwardingAsync(string adapter)
        {
            // PowerShell 读回不受系统语言影响（netsh show 输出是本地化的）
            string safe = adapter.Replace("'", "''");
            CmdResult r = await RunCmdAsync(
                "powershell -NoProfile -Command \"(Get-NetIPInterface -InterfaceAlias '" + safe +
                "' -AddressFamily IPv4).Forwarding\"", 20000);
            string outText = (r.Output ?? "").Trim();
            if (outText.IndexOf("Enabled", StringComparison.OrdinalIgnoreCase) >= 0) return "enabled";
            if (outText.IndexOf("Disabled", StringComparison.OrdinalIgnoreCase) >= 0) return "disabled";
            return "";
        }

        private async void RefreshGatewayStatusAsync()
        {
            if (lblGatewayStatus == null) return;
            string adapter = SelectedAdapter();
            int? router = ReadIpEnableRouter();
            string forwarding = string.IsNullOrEmpty(adapter) ? "" : await ReadForwardingAsync(adapter);
            gatewayOn = router.HasValue && router.Value == 1 && forwarding == "enabled";
            UpdateGatewayUI(adapter);
        }

        private void UpdateGatewayUI(string adapter)
        {
            btnGatewayToggle.Text = gatewayOn ? "关闭旁路网关" : "开启旁路网关";
            ((MaterialButton)btnGatewayToggle).FillColor = gatewayOn ? accentColor : cardColor;
            ((MaterialButton)btnGatewayToggle).BorderColor = gatewayOn ? accentColor : borderColor;
            btnGatewayToggle.ForeColor = gatewayOn ? Color.White : accentColor;
            btnGatewayToggle.Invalidate();
            NetSnapshot snap = string.IsNullOrEmpty(adapter) ? null : GetCurrentSnapshot(adapter);
            string localIp = snap != null && !string.IsNullOrEmpty(snap.IP) ? snap.IP : "本机 IP";
            lblGatewayStatus.Text = gatewayOn
                ? "已开启：别的设备网关填 " + localIp + "，DNS 填 " + localIp +
                  "（需 Clash TUN 接管 DNS，否则 DNS 填路由器/公共 DNS）"
                : "已关闭。开启后别的设备网关填 " + localIp + "，代理由 Clash TUN 接管";
        }

        // RouteForwarder 原理：节点/DNS 地址加直连路由走物理网关，防止 TUN 把节点连接也卷进去形成环路
        private async Task ApplyNodeRoutesAsync(string adapter, bool add)
        {
            NetSnapshot snap = GetCurrentSnapshot(adapter);
            string gw = snap != null && !string.IsNullOrEmpty(snap.Gateway) ? snap.Gateway : txtGateway.Text.Trim();
            if (string.IsNullOrEmpty(gw)) return;
            string[] hosts = (txtNodeRoute.Text ?? "").Split(new char[]{',',';',' '}, StringSplitOptions.RemoveEmptyEntries);
            foreach (string h in hosts)
            {
                try
                {
                    IPAddress[] addrs = await Dns.GetHostAddressesAsync(h.Trim());
                    foreach (IPAddress a in addrs)
                    {
                        if (a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                        // 必须指定物理网卡接口号，否则路由会绑到 TUN 接口上形成环路（RouteForwarder 源码做法）
                        string ifPart = "";
                        CmdResult ifRes = await RunCmdAsync(
                            "powershell -NoProfile -Command \"(Get-NetAdapter -Name '" + adapter + "').ifIndex\"", 15000);
                        string ifIdx = (ifRes.Output ?? "").Trim();
                        if (ifIdx.Length > 0) ifPart = " IF " + ifIdx;
                        string cmd = add
                            ? "route add " + a + " mask 255.255.255.255 " + gw + ifPart
                            : "route delete " + a + " mask 255.255.255.255 " + gw;
                        await RunCmdAsync(cmd, 15000);
                    }
                } catch { }
            }
            await ApplyChinaRoutesAsync(adapter, gw, add);
        }

        // 国内 IP 段直连路由（RouteForwarder china_ip_list），批量 route 命令
        private async Task ApplyChinaRoutesAsync(string adapter, string gw, bool add)
        {
            try
            {
                string cache = Path.Combine(configDir, "china_ip_list.txt");
                if (!File.Exists(cache))
                {
                    using (WebClient wc = new WebClient())
                        await wc.DownloadFileTaskAsync(
                            "https://raw.githubusercontent.com/bulianglin/demo/main/RouteForwarder/list/china_ip_list.txt", cache);
                }
                CmdResult ifRes = await RunCmdAsync(
                    "powershell -NoProfile -Command \"(Get-NetAdapter -Name '" + adapter + "').ifIndex\"", 15000);
                string ifIdx = (ifRes.Output ?? "").Trim();
                StringBuilder sb = new StringBuilder();
                foreach (string line in File.ReadAllLines(cache))
                {
                    string[] p = line.Trim().Split('/');
                    if (p.Length != 2) continue;
                    int prefix; if (!int.TryParse(p[1], out prefix)) continue;
                    uint maskU = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
                    string mask = new IPAddress(BitConverter.GetBytes(maskU).Reverse().ToArray()).ToString();
                    sb.AppendLine(add
                        ? "route add " + p[0] + " mask " + mask + " " + gw + (ifIdx.Length > 0 ? " IF " + ifIdx : "")
                        : "route delete " + p[0] + " mask " + mask + " " + gw);
                }
                string bat = Path.Combine(Path.GetTempPath(), "ipswitcher-china-routes.bat");
                File.WriteAllText(bat, sb.ToString());
                await RunCmdAsync("cmd /c \"" + bat + "\"", 180000);
            } catch { }
        }

        private async void BtnGatewayToggle_Click(object sender, EventArgs e)
        {
            if (gatewayBusy) return;
            string adapter = SelectedAdapter();
            if (string.IsNullOrEmpty(adapter)) { SetStatus("旁路网关操作失败：未找到有效网卡。", Color.FromArgb(217, 48, 37)); return; }
            gatewayBusy = true;
            btnGatewayToggle.Enabled = false;
            try
            {
                if (!gatewayOn)
                {
                    if (string.IsNullOrEmpty(txtNodeRoute.Text.Trim()))
                    { SetStatus("旁路网关未开启：先填节点域名/IP，否则 TUN 环路会断网。", Color.FromArgb(217, 48, 37)); return; }
                    NetSnapshot curSnap = GetCurrentSnapshot(adapter);
                    if (curSnap != null && !string.IsNullOrEmpty(curSnap.Gateway) &&
                        curSnap.Gateway != txtGateway.Text.Trim())
                    { SetStatus("旁路网关未开启：电脑当前网关是 " + curSnap.Gateway + "，与填写的 " + txtGateway.Text.Trim() + " 不一致，先连对网络。", Color.FromArgb(217, 48, 37)); return; }
                    SetStatus("正在开启旁路网关（IP 转发 + 防火墙放行）…", Color.FromArgb(227, 116, 0));
                    // 先记原值，关闭时原样恢复（只记第一次，避免覆盖）
                    int? origRouter = ReadIpEnableRouter();
                    string origForwarding = await ReadForwardingAsync(adapter);
                    if (string.IsNullOrEmpty(config.GatewayOrigRouter) &&
                        string.IsNullOrEmpty(config.GatewayOrigForwarding))
                    {
                        config.GatewayOrigRouter = origRouter.HasValue ? origRouter.Value.ToString() : "none";
                        config.GatewayOrigForwarding = origForwarding.Length > 0 ? origForwarding : "disabled";
                        SaveConfig();
                    }
                    config.NodeRoute = txtNodeRoute.Text.Trim(); SaveConfig();
                    await ApplyNodeRoutesAsync(adapter, true);
                    bool regOk = WriteIpEnableRouter(1);
                    // RouteForwarder 源码：只开物理网卡转发（netsh set interface <ifindex>），TUN 不开
                    CmdResult rf = await RunCmdAsync(
                        "netsh interface ipv4 set interface " + Quote(adapter) + " forwarding=enabled", 20000);
                    await RunCmdAsync("netsh advfirewall firewall delete rule name=" + Quote(GatewayFwRuleIn), 15000);
                    await RunCmdAsync("netsh advfirewall firewall delete rule name=" + Quote(GatewayFwRuleOut), 15000);
                    CmdResult fwIn = await RunCmdAsync(
                        "netsh advfirewall firewall add rule name=" + Quote(GatewayFwRuleIn) +
                        " dir=in action=allow protocol=any profile=any enable=yes", 15000);
                    CmdResult fwOut = await RunCmdAsync(
                        "netsh advfirewall firewall add rule name=" + Quote(GatewayFwRuleOut) +
                        " dir=out action=allow protocol=any profile=any enable=yes", 15000);
                    // 回读验证
                    int? afterRouter = ReadIpEnableRouter();
                    string afterForwarding = await ReadForwardingAsync(adapter);
                    gatewayOn = afterRouter.HasValue && afterRouter.Value == 1 && afterForwarding == "enabled";
                    UpdateGatewayUI(adapter);
                    if (gatewayOn && regOk && rf.Success && fwIn.Success && fwOut.Success)
                    {
                        SetStatus("旁路网关已开启。别的设备网关填本机 IP，DNS 填 1.1.1.1；代理另开 Clash TUN。首次开启后重启电脑一次再开 TUN。无线网卡若断网，关旁路网关恢复。",
                            Color.FromArgb(24, 128, 56));
                        Log("GATEWAY ON OK adapter=" + adapter);
                    }
                    else
                    {
                        SetStatus("旁路网关开启未完全生效（转发=" + afterForwarding +
                            "，防火墙入=" + fwIn.Success + " 出=" + fwOut.Success + "），请检查后重试。",
                            Color.FromArgb(217, 48, 37));
                        Log("GATEWAY ON FAIL adapter=" + adapter + " forwarding=" + afterForwarding);
                    }
                }
                else
                {
                    SetStatus("正在关闭旁路网关，恢复开启前原值…", Color.FromArgb(227, 116, 0));
                    int? restoreRouter = null;
                    int parsedRouter;
                    if (config.GatewayOrigRouter != "none" &&
                        int.TryParse(config.GatewayOrigRouter, out parsedRouter))
                        restoreRouter = parsedRouter;
                    await ApplyNodeRoutesAsync(adapter, false);
                    bool regOk = WriteIpEnableRouter(restoreRouter);
                    string restoreForwarding = config.GatewayOrigForwarding == "enabled" ? "enabled" : "disabled";
                    CmdResult rf = await RunCmdAsync(
                        "netsh interface ipv4 set interface " + Quote(adapter) +
                        " forwarding=" + restoreForwarding, 20000);
                    await RunCmdAsync("netsh advfirewall firewall delete rule name=" + Quote(GatewayFwRuleIn), 15000);
                    await RunCmdAsync("netsh advfirewall firewall delete rule name=" + Quote(GatewayFwRuleOut), 15000);
                    int? afterRouter = ReadIpEnableRouter();
                    string afterForwarding = await ReadForwardingAsync(adapter);
                    bool restored = regOk && rf.Success &&
                        ((restoreRouter.HasValue && afterRouter.HasValue && afterRouter.Value == restoreRouter.Value) ||
                         (!restoreRouter.HasValue && !afterRouter.HasValue)) &&
                        afterForwarding == restoreForwarding;
                    gatewayOn = afterRouter.HasValue && afterRouter.Value == 1 && afterForwarding == "enabled";
                    if (restored)
                    {
                        config.GatewayOrigRouter = "";
                        config.GatewayOrigForwarding = "";
                        SaveConfig();
                    }
                    UpdateGatewayUI(adapter);
                    if (restored)
                    {
                        SetStatus("旁路网关已关闭，已恢复开启前原值，防火墙放行规则已删除。", Color.FromArgb(24, 128, 56));
                        Log("GATEWAY OFF OK adapter=" + adapter);
                    }
                    else
                    {
                        SetStatus("旁路网关关闭未完全恢复（转发=" + afterForwarding + "），请手动检查。", Color.FromArgb(217, 48, 37));
                        Log("GATEWAY OFF FAIL adapter=" + adapter + " forwarding=" + afterForwarding);
                    }
                }
            }
            finally { gatewayBusy = false; btnGatewayToggle.Enabled = true; }
        }

        private async Task<bool> RestoreSnapshotAsync(NetSnapshot snap)
        {
            if (snap == null) return false;
            try
            {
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
                config.ExtraIP = GetJsonValue(json, "ExtraIP", config.ExtraIP);
                config.ExtraMask = GetJsonValue(json, "ExtraMask", config.ExtraMask);
                config.GatewayOrigRouter = GetJsonValue(json, "GatewayOrigRouter", "");
                config.GatewayOrigForwarding = GetJsonValue(json, "GatewayOrigForwarding", "");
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
                AppendJson(sb, "ExtraIP", config.ExtraIP, true);
                AppendJson(sb, "ExtraMask", config.ExtraMask, true);
                AppendJson(sb, "GatewayOrigRouter", config.GatewayOrigRouter, true);
                AppendJson(sb, "GatewayOrigForwarding", config.GatewayOrigForwarding, false);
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
            TextRenderer.DrawText(e.Graphics, this.Text, this.Font, r, text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }
}
