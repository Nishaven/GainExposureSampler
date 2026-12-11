// ============================================================
// 文件：MainForm.cs
// 模块：UI（主窗体）
// 说明：采样工具主窗体：① 相机列表（枚举/打开/关闭）② 采样参数面板
//       （增益与曝光上下限、步进、拍照间隔、输出格式）③ 图像预览与进度
//       ④ 运行日志。采样任务由 Core.SamplerEngine 在后台线程执行，
//       界面通过事件回调刷新，避免取流被 UI 阻塞。
//       2026-12-07：存图路径固定为 运行资料\采样图片（受信任目录），
//       删除自定义保存路径功能，新增「打开存图路径」按钮。
//       2026-12-10：② 采样参数与任务 面板改为顶部标签页，新增独立功能区
//       「持续软触发」（Core.SoftTriggerEngine）：手动启动后循环软触发采帧
//       仅刷新预览、不存图；曝光/增益运行中实时修改立即生效；
//       与采样任务互斥——任一功能运行期间禁止切换标签页。
// ============================================================
using GainExposureSampler.Core;
using GainExposureSampler.Logging;
using Sunny.UI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace GainExposureSampler.UI
{
    /// <summary>
    /// 主窗体
    /// </summary>
    public class MainForm : UIForm
    {
        // ===== 数据 =====
        readonly List<CameraInfo> m_cameras = new List<CameraInfo>();
        readonly CameraDevice m_device = new CameraDevice();
        SamplerConfig m_config = SamplerConfig.Load();
        SamplerEngine m_engine;

        // ===== 控件：相机（顶部列表 + 下方详情）=====
        UIDataGridView m_camList;
        readonly UILabel[] m_detailValues = new UILabel[10];
        UIButton m_btnRefresh, m_btnOpen, m_btnClose;
        UILabel m_labCamera;

        // ===== 控件：参数 =====
        UITextBox m_txtMinExp, m_txtMaxExp, m_txtStepExp, m_txtMinGain, m_txtMaxGain, m_txtStepGain;
        UITextBox m_txtInterval, m_txtSettle, m_txtTimeout, m_txtCount, m_txtDisk, m_txtTaskName, m_txtJpegQuality, m_txtCustomSaveDir;
        UIComboBox m_cmbFormat, m_cmbTrigger, m_cmbOrder, m_cmbChannel, m_cmbSoftChannel;
        UICheckBox m_chkActualName;
        UIButton m_btnSaveConfig, m_btnSingle, m_btnStart, m_btnStop, m_btnOpenSaveDir, m_btnOpenCustomSaveDir;
        UILabel m_labPlan, m_labExpRange, m_labGainRange, m_labSavePath;

        // ===== 控件：持续软触发（② 面板内独立标签页，与采样任务互斥）=====
        TabControl m_tabs;
        TabPage m_pageSample, m_pageSoftLive, m_pageSystem, m_pageVidi;
        UITextBox m_txtSoftExp, m_txtSoftGain, m_txtSoftSettle, m_txtSoftInterval;
        UIButton m_btnSoftStart, m_btnSoftStop;
        UILabel m_labSoftStatus;
        SoftTriggerEngine m_softLive;

        // ===== 控件：预览与日志 =====
        PictureBox m_preview;
        UIProcessBar m_progress;
        UILabel m_labProgress;
        UIDataGridView m_logGrid;
        Timer m_liveTimer, m_uiTimer;
        readonly Queue<Log.UiLogEntry> m_logQueue = new Queue<Log.UiLogEntry>();
        readonly object m_logLock = new object();

        const int RowH = 36;

        /// <summary>主窗体构造：装配界面、加载配置并枚举相机</summary>
        public MainForm()
        {
            try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            BuildUi();
            ApplyConfigToUi();
            Log.InitializeUiLog();
            Log.UiLogPublished += OnLogPublished;
            this.Load += (s, e) => RefreshCameras();
            this.FormClosing += MainForm_FormClosing;
        }

        #region 界面装配

        void BuildUi()
        {
            Name = "MainForm";
            Text = "增益曝光采样工具";
            Font = new Font("微软雅黑", 10.5F);
            ClientSize = new Size(1440, 860);
            MinimumSize = new Size(1200, 730);
            StartPosition = FormStartPosition.CenterScreen;
            WindowState = FormWindowState.Maximized;
            ZoomScaleRect = new Rectangle(15, 15, 1440, 860);

            // 布局（②③位置互换）：① 相机(左) | ③ 预览与进度(中, Fill) | ② 采样参数与任务(右)
            // ④ 运行日志(底)。参数面板内部有大量输入控件，必须给足宽度（620），
            // 否则第 2/3 列参数会被裁切、无法输入——这是此前「输入输出异常」的根因。
            UITitlePanel pCamera = new UITitlePanel { Dock = DockStyle.Left, Text = "① 相机", TitleHeight = 34, Width = 360, Padding = new Padding(6) };
            UITitlePanel pPreview = new UITitlePanel { Dock = DockStyle.Fill, Text = "③ 预览与进度", TitleHeight = 34, Padding = new Padding(6) };
            UITitlePanel pParam = new UITitlePanel { Dock = DockStyle.Right, Text = "② 采样参数与任务", TitleHeight = 34, Width = 620, Padding = new Padding(6) };
            UITitlePanel pLog = new UITitlePanel { Dock = DockStyle.Bottom, Text = "④ 运行日志", TitleHeight = 34, Height = 330, Padding = new Padding(6) };
            // 停靠顺序：Fill 控件先加，边缘控件后加（后加者先停靠、占据边缘），
            // 这样 pPreview 才能正确填充剩余中间区域。
            Controls.Add(pPreview);
            Controls.Add(pParam);
            Controls.Add(pLog);
            Controls.Add(pCamera);

            BuildCameraPanel(pCamera);
            BuildParamPanel(pParam);
            BuildPreviewPanel(pPreview);
            BuildLogPanel(pLog);

            m_liveTimer = new Timer { Interval = 220 };
            m_liveTimer.Tick += (s, e) => LivePreviewTick();
            m_uiTimer = new Timer { Interval = 250 };
            m_uiTimer.Tick += (s, e) => FlushUi();
            m_uiTimer.Start();
        }

        void BuildCameraPanel(UITitlePanel panel)
        {
            // 相机区改为「顶部列表 + 下方详情」：
            // 上半部为相机列表（多相机时右侧出现竖向滚动条），点击某台相机后下半部显示其详情。
            UISplitContainer split = new UISplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Horizontal,
                SplitterDistance = 180,
                SplitterWidth = 6,
                Panel1MinSize = 100,
                Panel2MinSize = 140
            };

            // ---------- 上：相机列表（带滚动条） ----------
            m_camList = new UIDataGridView
            {
                Dock = DockStyle.Fill,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                ReadOnly = true,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                ScrollBars = ScrollBars.Vertical,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
                ColumnHeadersHeight = 28,
                RowTemplate = { Height = 26 }
            };
            m_camList.AddColumn("Index", "Index", 60, DataGridViewContentAlignment.MiddleCenter, false);
            m_camList.AddColumn("Model", "Model", 170, DataGridViewContentAlignment.MiddleLeft, false);
            m_camList.AddColumn("Serial", "Serial", 130, DataGridViewContentAlignment.MiddleLeft, false);
            m_camList.SelectionChanged += (s, e) => OnCameraSelected();
            split.Panel1.Controls.Add(m_camList);

            // ---------- 下：选中相机详情（Index/IP/Model/Type/Serial） ----------
            UITitlePanel detailPanel = new UITitlePanel
            {
                Dock = DockStyle.Fill,
                Text = "相机详情",
                TitleHeight = 28,
                Padding = new Padding(6)
            };
            m_labCamera = new UILabel
            {
                Dock = DockStyle.Top,
                Height = 24,
                Text = "未选择相机",
                ForeColor = Color.DodgerBlue,
                TextAlign = ContentAlignment.MiddleLeft
            };

            // 2026-12-10：详情改为「每项信息独占一行」的单列布局（Index/IP/Model/Type/Serial），
            // 内容不变，整行展示不堆叠、不换行挤压。
            TableLayoutPanel detailTable = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = DetailNames.Length,
                BackColor = Color.Transparent
            };
            detailTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            for (int i = 0; i < DetailNames.Length; i++)
            {
                detailTable.RowStyles.Add(new RowStyle(SizeType.Absolute, 26F));
                UILabel val = new UILabel
                {
                    Text = DetailNames[i] + "：-",
                    Dock = DockStyle.Fill,
                    TextAlign = ContentAlignment.MiddleLeft,
                    ForeColor = Color.Black,
                    AutoEllipsis = true
                };
                detailTable.Controls.Add(val, 0, i);
                m_detailValues[i] = val;
            }

            detailPanel.Controls.Add(detailTable);
            detailPanel.Controls.Add(m_labCamera);
            split.Panel2.Controls.Add(detailPanel);
            panel.Controls.Add(split);

            // ---------- 底部按钮条 ----------
            UIPanel bar = new UIPanel { Dock = DockStyle.Bottom, Height = 46 };
            m_btnRefresh = NewButton("m_btnRefresh", "刷新相机", 6, 8, 104);
            m_btnRefresh.Click += (s, e) => RefreshCameras();
            m_btnOpen = NewButton("m_btnOpen", "打开相机", 116, 8, 104);
            m_btnOpen.FillColor = Color.FromArgb(22, 155, 81);
            m_btnOpen.Click += (s, e) => OpenSelectedCamera();
            m_btnClose = NewButton("m_btnClose", "关闭相机", 226, 8, 104);
            m_btnClose.FillColor = Color.FromArgb(120, 125, 132);
            m_btnClose.Click += (s, e) => CloseCamera();
            bar.Controls.Add(m_btnRefresh);
            bar.Controls.Add(m_btnOpen);
            bar.Controls.Add(m_btnClose);
            panel.Controls.Add(bar);
        }

        /// <summary>序列号显示上限：20 字符（超出加省略号）</summary>
        const int SerialMaxChars = 20;

        /// <summary>相机详情各行信息名（顺序与 m_detailValues 下标一致，每项独占一行）</summary>
        static readonly string[] DetailNames =
        {
            "INDEX",      // 枚举序号
            "设备名称",   // 本机网卡连接名匹配；无则「交换机协议联入」
            "物理地址",   // 设备 MAC
            "设备型号",   // MODEL
            "序列号",     // SN
            "IP地址",     // 仅 GigE
            "子网掩码",   // 仅 GigE
            "网关",       // 仅 GigE
            "厂商",       // Manufacturer
            "设备版本"    // DeviceVersion / 固件
        };

        /// <summary>按上限截断字符串（超长时保留末尾，便于识别差异部分）</summary>
        static string Clamp(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "-";
            if (s.Length <= max) return s;
            return s.Substring(0, Math.Max(0, max - 1)) + "…";
        }

        void BuildParamPanel(UITitlePanel panel)
        {
            // 参数面板位于右侧，宽度 620（内容区约 600）。采用「每行 2 列」紧凑排布，
            // 保证所有输入框都在可视宽度内，不会再出现第 3 列被裁切、无法输入的问题。
            // 2026-12-10：面板顶部改为标签页（置顶），把原「采样任务」与新增
            // 「持续软触发」拆成两个独立功能区；任一功能运行期间禁止切换到另一页，
            // 避免两套取流逻辑同时占用同一台相机。
            m_tabs = new TabControl
            {
                Name = "m_tabs",
                Dock = DockStyle.Fill,
                Font = new Font("微软雅黑", 10.5F)
            };
            m_pageSample = new TabPage("曝光增益步进采样");
            m_pageSoftLive = new TabPage("持续软触发");
            m_pageSystem = new TabPage("基础系统参数");
            m_pageVidi = new TabPage("VIDI 识别");
            m_tabs.TabPages.Add(m_pageSystem);
            m_tabs.TabPages.Add(m_pageSoftLive);
            m_tabs.TabPages.Add(m_pageSample);
            m_tabs.TabPages.Add(m_pageVidi);
            m_tabs.Selecting += Tabs_Selecting;
            panel.Controls.Add(m_tabs);

            UIPanel host = new UIPanel { Dock = DockStyle.Fill };
            m_pageSample.Controls.Add(host);

            const int labelW = 92, boxW = 150;
            int colA = 10, colB = 306;   // 两列起点：10 与 306，列间距足够放 label+box(242)

            // ===== 曝光参数组 =====
            // 第 0 行：曝光允许范围 + 当前值（打开相机后自动读取）
            m_labExpRange = new UILabel { Name = "m_labExpRange", Location = new Point(colA, 12 + 0 * RowH + 5), Size = new Size(590, 24), ForeColor = Color.DodgerBlue, Text = "曝光允许范围：未读取（打开相机后自动显示）" };
            host.Controls.Add(m_labExpRange);
            // 第 1 行：曝光下限 / 曝光上限
            m_txtMinExp = AddParam(host, "曝光下限 μs", colA, labelW, boxW, 1, true);
            m_txtMaxExp = AddParam(host, "曝光上限 μs", colB, labelW, boxW, 1, true);
            // 第 2 行：曝光步进
            m_txtStepExp = AddParam(host, "曝光步进 μs", colA, labelW, boxW, 2, true);

            // 第 3 行：曝光 / 增益分组分隔线（上下各保留 ≥4px 空余）
            host.Controls.Add(HLine(colA, 12 + 3 * RowH, 590));

            // ===== 增益参数组 =====
            // 第 4 行：增益允许范围 + 当前值
            m_labGainRange = new UILabel { Name = "m_labGainRange", Location = new Point(colA, 12 + 4 * RowH + 5), Size = new Size(590, 24), ForeColor = Color.DodgerBlue, Text = "增益允许范围：未读取（打开相机后自动显示）" };
            host.Controls.Add(m_labGainRange);
            // 第 5 行：增益下限 / 增益上限
            m_txtMinGain = AddParam(host, "增益下限 dB", colA, labelW, boxW, 5, true);
            m_txtMaxGain = AddParam(host, "增益上限 dB", colB, labelW, boxW, 5, true);
            // 第 6 行：增益步进
            m_txtStepGain = AddParam(host, "增益步进 dB", colA, labelW, boxW, 6, true);

            // 第 7 行：增益组与其它参数的分隔线
            host.Controls.Add(HLine(colA, 12 + 7 * RowH, 590));

            // 第 8 行：拍照间隔 / 稳定延时
            m_txtInterval = AddParam(host, "拍照间隔 ms", colA, labelW, boxW, 8, false);
            m_txtSettle = AddParam(host, "稳定延时 ms", colB, labelW, boxW, 8, false);
            // 第 9 行：取图超时 / 每组张数
            m_txtTimeout = AddParam(host, "取图超时 ms", colA, labelW, boxW, 9, false);
            m_txtCount = AddParam(host, "每组张数", colB, labelW, boxW, 9, false);
            // 第 10 行：触发方式
            m_cmbTrigger = AddCombo(host, "触发方式", colA, 10, "软触发", "连续采集");

            // 第 11 行：任务名称 / 命名方式勾选
            int y = 12 + 11 * RowH;
            host.Controls.Add(new UILabel { Text = "任务名称", Location = new Point(colA, y + 5), Size = new Size(70, 24), TextAlign = ContentAlignment.MiddleLeft });
            m_txtTaskName = new UITextBox { Name = "m_txtTaskName", Location = new Point(colA + 72, y), Size = new Size(190, 29), Text = "采样任务" };
            host.Controls.Add(m_txtTaskName);
            m_chkActualName = new UICheckBox
            {
                Name = "m_chkActualName",
                Text = "文件名用实际回读值",
                Location = new Point(colB, y + 2),
                Size = new Size(210, 24),
                Checked = true
            };
            host.Controls.Add(m_chkActualName);

            // 第 12 行：自定义存图路径 / 打开存图路径
            y = 12 + 12 * RowH;
            host.Controls.Add(new UILabel { Text = "自定义存图路径", Location = new Point(colA, y + 5), Size = new Size(92, 24), TextAlign = ContentAlignment.MiddleLeft });
            m_txtCustomSaveDir = new UITextBox { Name = "m_txtCustomSaveDir", Location = new Point(colA + 92, y), Size = new Size(320, 29), Text = AppPaths.Info.ImageDirectory };
            host.Controls.Add(m_txtCustomSaveDir);
            m_btnOpenCustomSaveDir = NewButton("m_btnOpenCustomSaveDir", "打开存图路径", colA + 420, y, 130);
            m_btnOpenCustomSaveDir.FillColor = Color.FromArgb(120, 125, 132);
            m_btnOpenCustomSaveDir.Click += (s, e) => OpenCustomSaveDir();
            host.Controls.Add(m_btnOpenCustomSaveDir);

            // 第 13 行：操作按钮组（4 个等宽按钮，占满整行）
            y = 12 + 13 * RowH;
            m_btnSaveConfig = NewButton("m_btnSaveConfig", "保存配置", colA, y, 140);
            m_btnSaveConfig.Click += (s, e) => SaveConfigFromUi();
            m_btnSingle = NewButton("m_btnSingle", "单张试拍", colA + 148, y, 140);
            m_btnSingle.Click += (s, e) => SingleShot();
            m_btnStart = NewButton("m_btnStart", "开始采样", colA + 296, y, 140);
            m_btnStart.FillColor = Color.FromArgb(22, 155, 81);
            m_btnStart.Click += (s, e) => StartSampling();
            m_btnStop = NewButton("m_btnStop", "停止", colA + 444, y, 140);
            m_btnStop.FillColor = Color.FromArgb(230, 80, 80);
            m_btnStop.Enabled = false;
            m_btnStop.Click += (s, e) => StopSampling();
            host.Controls.Add(m_btnSaveConfig);
            host.Controls.Add(m_btnSingle);
            host.Controls.Add(m_btnStart);
            host.Controls.Add(m_btnStop);

            // 第 14 行：计划张数提示
            m_labPlan = new UILabel { Name = "m_labPlan", Location = new Point(colA, 12 + 14 * RowH), Size = new Size(590, 24), ForeColor = Color.DodgerBlue, Text = "计划张数：-" };
            host.Controls.Add(m_labPlan);

            // 持续软触发的曝光/增益与采样任务曝光下限/增益下限双向同步
            m_txtMinExp.TextChanged += (s, e) => { if (m_txtSoftExp != null && m_txtSoftExp.Text != m_txtMinExp.Text) m_txtSoftExp.Text = m_txtMinExp.Text; };
            m_txtMinGain.TextChanged += (s, e) => { if (m_txtSoftGain != null && m_txtSoftGain.Text != m_txtMinGain.Text) m_txtSoftGain.Text = m_txtMinGain.Text; };

            BuildSoftTriggerPanel(m_pageSoftLive);
            BuildSystemPanel(m_pageSystem);
            BuildVidiPanel(m_pageVidi);
        }

        /// <summary>
        /// 基础系统参数标签页：集中存放「存图路径」与「存图设置」（JPEG 质量 / 遍历顺序 /
        /// 图像通道 / 磁盘下限 / 存图格式）。均为静态配置，不占用相机，与采样任务、持续软触发并列。
        /// </summary>
        void BuildSystemPanel(TabPage page)
        {
            UIPanel host = new UIPanel { Dock = DockStyle.Fill };
            page.Controls.Add(host);

            const int labelW = 92, boxW = 150;
            int colA = 10, colB = 306;   // 与采样任务页一致的两列布局

            // ===== 存图路径 =====
            host.Controls.Add(new UILabel
            {
                Text = "默认存图路径",
                Location = new Point(colA, 12 + 0 * RowH + 5),
                Size = new Size(labelW, 24),
                Font = new Font("微软雅黑", 10.5F, FontStyle.Bold),
                ForeColor = Color.SteelBlue,
                TextAlign = ContentAlignment.MiddleLeft
            });

            // 存图位置：路径显示扩充到 2 行（跨两列宽度），打开按钮独立一行
            int y = 12 + 1 * RowH;
            host.Controls.Add(new UILabel { Text = "存图位置", Location = new Point(colA, y + 5), Size = new Size(labelW, 24), TextAlign = ContentAlignment.MiddleLeft });
            m_labSavePath = new UILabel
            {
                Name = "m_labSavePath",
                Location = new Point(colA + labelW, y),
                Size = new Size(470, 48),
                Text = AppPaths.Info.ImageDirectory,
                ForeColor = Color.DimGray,
                TextAlign = ContentAlignment.TopLeft,
                AutoSize = false
            };
            host.Controls.Add(m_labSavePath);

            // 打开存图路径：独立一行
            y = 12 + 3 * RowH;
            m_btnOpenSaveDir = NewButton("m_btnOpenSaveDir", "打开默认存图路径", colA, y, 130);
            m_btnOpenSaveDir.FillColor = Color.FromArgb(120, 125, 132);
            m_btnOpenSaveDir.Click += (s, e) => OpenSaveDir();
            host.Controls.Add(m_btnOpenSaveDir);

            // ===== 存图设置 =====
            host.Controls.Add(new UILabel
            {
                Text = "存图设置",
                Location = new Point(colA, 12 + 4 * RowH + 5),
                Size = new Size(labelW, 24),
                Font = new Font("微软雅黑", 10.5F, FontStyle.Bold),
                ForeColor = Color.SteelBlue,
                TextAlign = ContentAlignment.MiddleLeft
            });

            // 第 5 行：JPEG 质量 / 遍历顺序
            m_txtJpegQuality = AddParam(host, "JPEG 质量", colA, labelW, boxW, 5, false);
            m_cmbOrder = AddComboWide(host, "遍历顺序", colB, labelW, boxW, 5, "增益外层", "曝光外层");
            // 第 6 行：图像通道 / 磁盘下限
            m_cmbChannel = AddComboWide(host, "图像通道", colA, labelW, boxW, 6, ImageChannelModeText.Items);
            m_cmbChannel.SelectedIndex = 0;
            m_cmbChannel.DropDownStyle = UIDropDownStyle.DropDownList;
            m_txtDisk = AddParam(host, "磁盘下限 MB", colB, labelW, boxW, 6, false);
            // 第 7 行：存图格式
            m_cmbFormat = AddComboWide(host, "存图格式", colA, labelW, boxW, 7, "BMP", "PNG", "JPEG", "TIFF");
        }

        /// <summary>
        /// VIDI 识别标签页：提供打开独立 VIDI 模型识别窗口的入口（单实例、非模态，
        /// 识别不占用相机，可在采样进行中同时识别已落盘的图片）。
        /// </summary>
        void BuildVidiPanel(TabPage page)
        {
            UIPanel host = new UIPanel { Dock = DockStyle.Fill };
            page.Controls.Add(host);

            UILabel lab = new UILabel
            {
                Text = "对已采集的图片进行 VIN 码批量识别与校验。\r\n点击下方按钮打开独立的识别窗口（默认全屏）。",
                Location = new Point(16, 24),
                Size = new Size(560, 48),
                ForeColor = Color.Gray,
                TextAlign = ContentAlignment.MiddleLeft
            };
            host.Controls.Add(lab);

            UIButton btnVidi = NewButton("m_btnVidi", "打开 VIDI 识别", 16, 96, 160);
            btnVidi.FillColor = Color.FromArgb(48, 110, 190);
            btnVidi.Click += (s, e) => OpenVidiRecognition();
            host.Controls.Add(btnVidi);
        }

        #region 持续软触发

        /// <summary>
        /// 持续软触发标签页：手动点击「启动软触发」后循环软触发采帧并实时刷新预览，
        /// 全程不保存图片；运行中修改曝光/增益立即生效（下一帧前下发相机）。
        /// </summary>
        void BuildSoftTriggerPanel(TabPage page)
        {
            UIPanel host = new UIPanel { Dock = DockStyle.Fill };
            page.Controls.Add(host);

            const int labelW = 92, boxW = 150;
            int colA = 10, colB = 306;   // 与采样任务页保持一致的两列布局

            // 第 0 行：曝光值 / 增益值（运行中修改实时生效）
            m_txtSoftExp = AddParam(host, "曝光值 μs", colA, labelW, boxW, 0, true);
            m_txtSoftGain = AddParam(host, "增益值 dB", colB, labelW, boxW, 0, true);
            // 第 1 行：稳定延时 / 触发间隔
            m_txtSoftSettle = AddParam(host, "稳定延时 ms", colA, labelW, boxW, 1, false);
            m_txtSoftInterval = AddParam(host, "触发间隔 ms", colB, labelW, boxW, 1, false);
            m_txtSoftExp.Text = "1000";
            m_txtSoftGain.Text = "0";
            m_txtSoftSettle.Text = "50";
            m_txtSoftInterval.Text = "100";
            m_txtSoftExp.TextChanged += OnSoftParamChanged;
            m_txtSoftGain.TextChanged += OnSoftParamChanged;
            m_txtSoftSettle.TextChanged += OnSoftParamChanged;
            m_txtSoftInterval.TextChanged += OnSoftParamChanged;
            // 软触发曝光/增益反向同步到采样任务曝光下限/增益下限
            m_txtSoftExp.TextChanged += (s, e) => { if (m_txtMinExp != null && m_txtMinExp.Text != m_txtSoftExp.Text) m_txtMinExp.Text = m_txtSoftExp.Text; };
            m_txtSoftGain.TextChanged += (s, e) => { if (m_txtMinGain != null && m_txtMinGain.Text != m_txtSoftGain.Text) m_txtMinGain.Text = m_txtSoftGain.Text; };

            // 第 2 行：启动 / 停止 + 输出通道（彩色相机可选，运行中实时切换）
            int y = 12 + 3 * RowH;
            m_btnSoftStart = NewButton("m_btnSoftStart", "启动软触发", colA, y, 130);
            m_btnSoftStart.FillColor = Color.FromArgb(22, 155, 81);
            m_btnSoftStart.Click += (s, e) => StartSoftLive();
            m_btnSoftStop = NewButton("m_btnSoftStop", "停止", colA + 140, y, 90);
            m_btnSoftStop.FillColor = Color.FromArgb(230, 80, 80);
            m_btnSoftStop.Enabled = false;
            m_btnSoftStop.Click += (s, e) => StopSoftLive();
            host.Controls.Add(m_btnSoftStart);
            host.Controls.Add(m_btnSoftStop);
            m_cmbSoftChannel = AddCombo(host, "输出通道", colB, 2, ImageChannelModeText.Items);
            m_cmbSoftChannel.SelectedIndex = 0;
            m_cmbSoftChannel.DropDownStyle = UIDropDownStyle.DropDownList;
            m_cmbSoftChannel.SelectedIndexChanged += (s, e) =>
            {
                // 运行中切换通道：立即生效（下一帧预览即按新通道输出）
                if (m_softLive != null && m_softLive.IsRunning)
                    m_softLive.Channel = ImageChannelModeText.FromIndex(m_cmbSoftChannel.SelectedIndex);
            };

            // 第 3 行：运行状态
            m_labSoftStatus = new UILabel
            {
                Name = "m_labSoftStatus",
                Location = new Point(colA, 12 + 4 * RowH),
                Size = new Size(590, 24),
                ForeColor = Color.DodgerBlue,
                Text = "空闲（未启动）"
            };
            host.Controls.Add(m_labSoftStatus);

            // 第 4 行起：功能说明
            host.Controls.Add(new UILabel
            {
                Name = "lab_soft_note",
                Location = new Point(colA, 12 + 5 * RowH),
                Size = new Size(590, 100),
                ForeColor = Color.DimGray,
                Text = "说明：启动后以软触发方式持续采帧并实时刷新预览，不保存任何图片。\r\n运行中修改曝光/增益立即生效（下一帧触发前下发给相机）。\r\n本功能与采样任务互斥：任一功能运行期间无法切换标签页。"
            });
        }

        /// <summary>
        /// 标签页互斥：采样任务运行中禁止进入「持续软触发」页，
        /// 持续软触发运行中禁止切回「采样任务」页。
        /// </summary>
        void Tabs_Selecting(object sender, TabControlCancelEventArgs e)
        {
            if (e.TabPage == m_pageSoftLive && m_engine != null && m_engine.IsRunning)
            {
                e.Cancel = true;
                UIMessageTip.ShowWarning("采样任务运行中，请先停止任务再使用持续软触发");
            }
            else if (e.TabPage == m_pageSample && m_softLive != null && m_softLive.IsRunning)
            {
                e.Cancel = true;
                UIMessageTip.ShowWarning("持续软触发运行中，请先停止软触发再切换到采样任务");
            }
        }

        /// <summary>解析软触发页四个输入值（失败时弹提示并返回 false）</summary>
        bool TryCollectSoftParams(out double exp, out double gain, out int settle, out int interval)
        {
            exp = gain = 0;
            settle = interval = 0;
            if (!double.TryParse(m_txtSoftExp.Text.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out exp) || exp <= 0)
            {
                UIMessageTip.ShowWarning("曝光值必须是大于 0 的数字（μs）");
                return false;
            }
            if (!double.TryParse(m_txtSoftGain.Text.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out gain) || gain < 0)
            {
                UIMessageTip.ShowWarning("增益值必须是不小于 0 的数字（dB）");
                return false;
            }
            if (!int.TryParse(m_txtSoftSettle.Text.Trim(), out settle) || settle < 0)
            {
                UIMessageTip.ShowWarning("稳定延时必须是不小于 0 的整数（ms）");
                return false;
            }
            if (!int.TryParse(m_txtSoftInterval.Text.Trim(), out interval) || interval < 0)
            {
                UIMessageTip.ShowWarning("触发间隔必须是不小于 0 的整数（ms）");
                return false;
            }
            return true;
        }

        /// <summary>启动持续软触发：切软触发模式 → 后台循环采帧（仅预览，不存图）</summary>
        void StartSoftLive()
        {
            if (m_softLive != null && m_softLive.IsRunning) return;
            if (m_engine != null && m_engine.IsRunning)
            {
                UIMessageTip.ShowWarning("采样任务运行中，请先停止任务");
                return;
            }
            if (!m_device.IsOpen)
            {
                UIMessageTip.ShowWarning("请先打开相机");
                return;
            }
            double exp, gain;
            int settle, interval;
            if (!TryCollectSoftParams(out exp, out gain, out settle, out interval)) return;

            // 连续预览定时器与软触发会抢帧，先停掉
            m_liveTimer.Stop();
            m_device.ApplyTriggerMode("Software");

            m_softLive = new SoftTriggerEngine(m_device);
            m_softLive.ExposureUs = exp;
            m_softLive.GainDb = gain;
            m_softLive.SettleMs = settle;
            m_softLive.IntervalMs = interval;
            // 输出通道：黑白相机固定原样，彩色相机按界面选择（运行中可切换）
            m_softLive.Channel = m_device.IsColorCamera
                ? ImageChannelModeText.FromIndex(m_cmbSoftChannel.SelectedIndex)
                : ImageChannelMode.Color;
            m_softLive.FrameReady += OnSoftFrame;
            m_softLive.Finished += OnSoftLiveFinished;
            string msg;
            if (!m_softLive.Start(out msg))
            {
                m_softLive = null;
                UIMessageBox.ShowWarning(msg);
                return;
            }

            m_btnSoftStart.Enabled = false;
            m_btnSoftStop.Enabled = true;
            // 与采样任务互斥：软触发期间禁用采样侧与相机操作
            m_btnStart.Enabled = false;
            m_btnSingle.Enabled = false;
            m_btnOpen.Enabled = false;
            m_btnRefresh.Enabled = false;
            m_labSoftStatus.Text = "运行中……";
            Log.Info(string.Format("持续软触发已启动：曝光 {0} μs / 增益 {1} dB / 间隔 {2} ms（不存图）",
                TrimNum(exp), TrimNum(gain), interval));
        }

        /// <summary>停止持续软触发（当前帧处理完后退出）</summary>
        void StopSoftLive()
        {
            if (m_softLive != null) m_softLive.Stop();
            m_btnSoftStop.Enabled = false;
        }

        /// <summary>软触发参数输入实时下发：界面一改，下一帧前即生效</summary>
        void OnSoftParamChanged(object sender, EventArgs e)
        {
            if (m_softLive == null) return;
            double d;
            if (double.TryParse(m_txtSoftExp.Text.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out d) && d > 0)
                m_softLive.ExposureUs = d;
            if (double.TryParse(m_txtSoftGain.Text.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out d) && d >= 0)
                m_softLive.GainDb = d;
            int i;
            if (int.TryParse(m_txtSoftSettle.Text.Trim(), out i) && i >= 0) m_softLive.SettleMs = i;
            if (int.TryParse(m_txtSoftInterval.Text.Trim(), out i) && i >= 0) m_softLive.IntervalMs = i;
        }

        /// <summary>预览帧回调（后台线程触发）：转 UI 线程显示，显示完释放位图</summary>
        void OnSoftFrame(Bitmap bmp)
        {
            Action done = () =>
            {
                if (bmp != null) { ShowPreview(bmp); bmp.Dispose(); }
            };
            try { BeginInvoke(done); }
            catch { if (bmp != null) bmp.Dispose(); }
        }

        /// <summary>软触发结束回调（后台线程触发）→ UI 线程恢复控件与相机触发模式</summary>
        void OnSoftLiveFinished()
        {
            try { BeginInvoke(new Action(OnSoftLiveDone)); } catch { }
        }

        void OnSoftLiveDone()
        {
            m_btnSoftStart.Enabled = true;
            m_btnSoftStop.Enabled = false;
            m_btnStart.Enabled = true;
            m_btnSingle.Enabled = true;
            m_btnOpen.Enabled = true;
            m_btnRefresh.Enabled = true;
            SoftTriggerStats st = m_softLive != null ? m_softLive.Snapshot() : null;
            m_labSoftStatus.Text = st != null
                ? string.Format("已停止：共采 {0} 帧，失败 {1}，耗时 {2:0.0} 秒（未存图）", st.Frames, st.Errors, st.Elapsed.TotalSeconds)
                : "已停止";
            m_softLive = null;
            // 恢复采样任务页所选的触发方式与连续预览定时器
            if (m_device.IsOpen)
            {
                string mode = m_cmbTrigger.SelectedIndex == 1 ? "Continuous" : "Software";
                m_device.ApplyTriggerMode(mode);
                m_liveTimer.Enabled = mode == "Continuous";
            }
        }

        /// <summary>等待软触发工作线程退出（最多约 3.5 秒，相机操作前调用防并发）</summary>
        void WaitSoftLiveExit()
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (m_softLive != null && m_softLive.IsRunning && sw.ElapsedMilliseconds < 3500)
                System.Threading.Thread.Sleep(20);
        }

        #endregion

        void BuildPreviewPanel(UITitlePanel panel)
        {
            m_preview = new PictureBox
            {
                Name = "m_preview",
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(34, 38, 44),
                SizeMode = PictureBoxSizeMode.Zoom
            };
            UIPanel bar = new UIPanel { Dock = DockStyle.Bottom, Height = 84 };
            m_progress = new UIProcessBar
            {
                Name = "m_progress",
                Location = new Point(8, 10),
                Size = new Size(440, 28),
                Maximum = 100,
                Value = 0,
                ShowValue = false,
                ShowPercent = true
            };
            m_labProgress = new UILabel { Name = "m_labProgress", Location = new Point(8, 46), Size = new Size(440, 24), Text = "空闲", ForeColor = Color.DodgerBlue };
            bar.Controls.Add(m_progress);
            bar.Controls.Add(m_labProgress);
            panel.Controls.Add(m_preview);
            panel.Controls.Add(bar);
        }

        void BuildLogPanel(UITitlePanel panel)
        {
            m_logGrid = new UIDataGridView
            {
                Dock = DockStyle.Fill,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                ReadOnly = true,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect
            };
            m_logGrid.AddColumn("Time", "时间", 110, DataGridViewContentAlignment.MiddleCenter, false);
            m_logGrid.AddColumn("Level", "等级", 70, DataGridViewContentAlignment.MiddleCenter, false);
            m_logGrid.AddColumn("Message", "内容", 100, DataGridViewContentAlignment.MiddleLeft, false);
            m_logGrid.Columns["Message"].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            panel.Controls.Add(m_logGrid);
        }

        UIButton NewButton(string name, string text, int x, int y, int w)
        {
            return new UIButton { Name = name, Text = text, Location = new Point(x, y), Size = new Size(w, 32), Radius = 4 };
        }

        /// <summary>创建一条 1px 高的水平分隔线（浅灰），用于参数分组隔离</summary>
        UIPanel HLine(int x, int y, int w)
        {
            return new UIPanel { Location = new Point(x, y), Size = new Size(w, 1), FillColor = Color.FromArgb(205, 205, 205), Radius = 0 };
        }

        /// <summary>添加“标签 + 数值输入框”（row 为行号，从 0 起；allowDecimal 决定是否允许小数）</summary>
        UITextBox AddParam(Control host, string label, int x, int labelW, int boxW, int row, bool allowDecimal)
        {
            int y = 12 + row * RowH;
            host.Controls.Add(new UILabel
            {
                Name = "lab_" + label,
                Text = label,
                Location = new Point(x, y + 5),
                Size = new Size(labelW, 24),
                TextAlign = ContentAlignment.MiddleLeft
            });
            UITextBox box = new UITextBox
            {
                Name = "txt_" + label,
                Location = new Point(x + labelW, y),
                Size = new Size(boxW, 29),
                Type = allowDecimal ? UITextBox.UIEditType.Double : UITextBox.UIEditType.Integer
            };
            box.TextChanged += (s, e) => UpdatePlanHint();
            host.Controls.Add(box);
            return box;
        }

        /// <summary>添加“标签 + 下拉框”（固定宽度，落在指定行）</summary>
        UIComboBox AddCombo(Control host, string label, int x, int row, params string[] items)
        {
            int y = 12 + row * RowH;
            host.Controls.Add(new UILabel
            {
                Name = "lab_" + label,
                Text = label,
                Location = new Point(x, y + 5),
                Size = new Size(66, 24),
                TextAlign = ContentAlignment.MiddleLeft
            });
            UIComboBox cmb = new UIComboBox
            {
                Name = "cmb_" + label,
                Location = new Point(x + 68, y),
                Size = new Size(110, 29),
                DropDownStyle = UIDropDownStyle.DropDownList
            };
            cmb.Items.AddRange(items);
            host.Controls.Add(cmb);
            return cmb;
        }

        #endregion

        /// <summary>添加“标签 + 下拉框”（与 AddParam 同宽：label 92 + box 150，保证填写框与数值输入框尺寸一致）</summary>
        UIComboBox AddComboWide(Control host, string label, int x, int labelW, int boxW, int row, params string[] items)
        {
            int y = 12 + row * RowH;
            host.Controls.Add(new UILabel
            {
                Name = "lab_" + label,
                Text = label,
                Location = new Point(x, y + 5),
                Size = new Size(labelW, 24),
                TextAlign = ContentAlignment.MiddleLeft
            });
            UIComboBox cmb = new UIComboBox
            {
                Name = "cmb_" + label,
                Location = new Point(x + labelW, y),
                Size = new Size(boxW, 29),
                DropDownStyle = UIDropDownStyle.DropDownList
            };
            cmb.Items.AddRange(items);
            host.Controls.Add(cmb);
            return cmb;
        }

        #region 配置 ↔ 界面

        void ApplyConfigToUi()
        {
            m_txtMinExp.Text = Dbl(m_config.MinExposure);
            m_txtMaxExp.Text = Dbl(m_config.MaxExposure);
            m_txtStepExp.Text = Dbl(m_config.ExposureStep);
            m_txtMinGain.Text = Dbl(m_config.MinGain);
            m_txtMaxGain.Text = Dbl(m_config.MaxGain);
            m_txtStepGain.Text = Dbl(m_config.GainStep);
            // 持续软触发的曝光/增益初始值同步自采样任务曝光下限/增益下限
            m_txtSoftExp.Text = Dbl(m_config.MinExposure);
            m_txtSoftGain.Text = Dbl(m_config.MinGain);
            m_txtInterval.Text = m_config.CaptureIntervalMs.ToString();
            m_txtSettle.Text = m_config.ParameterSettleMs.ToString();
            m_txtTimeout.Text = m_config.GrabTimeoutMs.ToString();
            m_txtCount.Text = m_config.CaptureCountPerCombo.ToString();
            m_txtDisk.Text = m_config.MinFreeDiskMB.ToString();
            m_txtJpegQuality.Text = m_config.JpegQuality.ToString();
            m_labSavePath.Text = AppPaths.Info.ImageDirectory;
            m_txtCustomSaveDir.Text = string.IsNullOrWhiteSpace(m_config.SavePath) ? AppPaths.Info.ImageDirectory : m_config.SavePath;
            m_txtTaskName.Text = m_config.TaskName;
            m_cmbFormat.SelectedIndex = (int)m_config.ImageFormat;
            m_cmbTrigger.SelectedIndex = string.Equals(m_config.TriggerMode, "Continuous", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            m_cmbOrder.SelectedIndex = m_config.GainFirstOrder ? 0 : 1;
            m_cmbChannel.SelectedIndex = Math.Max(0, Math.Min(ImageChannelModeText.Items.Length - 1, m_config.ImageChannelIndex));
            m_chkActualName.Checked = m_config.UseActualValueInFileName;
            UpdatePlanHint();
        }

        bool CollectConfigFromUi(out string message)
        {
            SamplerConfig c = new SamplerConfig();
            double d;
            int i;
            if (!double.TryParse(m_txtMinExp.Text.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out d)) { message = "曝光下限不是合法数字"; return false; }
            c.MinExposure = d;
            if (!double.TryParse(m_txtMaxExp.Text.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out d)) { message = "曝光上限不是合法数字"; return false; }
            c.MaxExposure = d;
            if (!double.TryParse(m_txtStepExp.Text.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out d)) { message = "曝光步进不是合法数字"; return false; }
            c.ExposureStep = d;
            if (!double.TryParse(m_txtMinGain.Text.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out d)) { message = "增益下限不是合法数字"; return false; }
            c.MinGain = d;
            if (!double.TryParse(m_txtMaxGain.Text.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out d)) { message = "增益上限不是合法数字"; return false; }
            c.MaxGain = d;
            if (!double.TryParse(m_txtStepGain.Text.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out d)) { message = "增益步进不是合法数字"; return false; }
            c.GainStep = d;
            if (!int.TryParse(m_txtInterval.Text.Trim(), out i)) { message = "拍照间隔不是合法整数"; return false; }
            c.CaptureIntervalMs = i;
            if (!int.TryParse(m_txtSettle.Text.Trim(), out i)) { message = "稳定延时不是合法整数"; return false; }
            c.ParameterSettleMs = i;
            if (!int.TryParse(m_txtTimeout.Text.Trim(), out i)) { message = "取图超时不是合法整数"; return false; }
            c.GrabTimeoutMs = i;
            if (!int.TryParse(m_txtCount.Text.Trim(), out i)) { message = "每组张数不是合法整数"; return false; }
            c.CaptureCountPerCombo = Math.Max(1, i);
            if (!int.TryParse(m_txtDisk.Text.Trim(), out i)) { message = "磁盘下限不是合法整数"; return false; }
            c.MinFreeDiskMB = i;
            if (!int.TryParse(m_txtJpegQuality.Text.Trim(), out i)) { message = "JPEG 质量不是合法整数"; return false; }
            if (i < 50 || i > 99) { message = "JPEG 质量须在 50~99 之间"; return false; }
            c.JpegQuality = i;

            // 自定义存图路径：为空/空白时回退到默认存图路径（运行资料\采样图片）
            string customSave = (m_txtCustomSaveDir == null ? string.Empty : m_txtCustomSaveDir.Text).Trim();
            c.SavePath = string.IsNullOrWhiteSpace(customSave) ? AppPaths.Info.ImageDirectory : customSave;
            c.TaskName = string.IsNullOrWhiteSpace(m_txtTaskName.Text) ? "采样任务" : m_txtTaskName.Text.Trim();
            c.ImageFormat = (OutputImageFormat)Math.Max(0, m_cmbFormat.SelectedIndex);
            c.TriggerMode = m_cmbTrigger.SelectedIndex == 1 ? "Continuous" : "Software";
            c.GainFirstOrder = m_cmbOrder.SelectedIndex != 1;
            c.ImageChannelIndex = Math.Max(0, m_cmbChannel.SelectedIndex);
            c.UseActualValueInFileName = m_chkActualName.Checked;
            c.CameraSerialNumber = m_config.CameraSerialNumber;
            c.CameraModel = m_config.CameraModel;
            if (!c.Validate(out message)) return false;
            m_config = c;
            return true;
        }

        void SaveConfigFromUi()
        {
            string msg;
            if (!CollectConfigFromUi(out msg))
            {
                UIMessageBox.ShowWarning(msg);
                return;
            }
            m_config.Save();
            UpdatePlanHint();
            UIMessageBox.ShowSuccess("配置已保存");
        }

        static string Dbl(double v)
        {
            // 截断到 3 位小数（不四舍五入）：整数去小数显示（如 0、1000），
            // 非整数固定 3 位小数（如 0.100），0 直接显示为 0。
            decimal d = (decimal)v;
            decimal t = decimal.Truncate(d * 1000m) / 1000m;
            if (t == decimal.Truncate(t)) return t.ToString("0", CultureInfo.InvariantCulture);
            return t.ToString("0.000", CultureInfo.InvariantCulture);
        }

        /// <summary>数值转文件名片段（小数点转下划线，去掉多余 0），用于 YY-MM-DD-HH-MM-SS-曝光-增益 命名</summary>
        static string TrimNum(double v)
        {
            return v.ToString("0.###", CultureInfo.InvariantCulture).Replace('.', '_');
        }

        void UpdatePlanHint()
        {
            if (m_labPlan == null) return;
            SamplerConfig t = PeekConfig();
            if (t == null)
            {
                m_labPlan.Text = "计划张数：参数待完善";
                return;
            }
            int g = t.GainValues().Count, e = t.ExposureValues().Count;
            m_labPlan.Text = string.Format("计划张数：增益 {0} 档 × 曝光 {1} 档 × 每组 {2} 张 = {3} 张，预计约 {4:0.0} 分钟",
                g, e, t.CaptureCountPerCombo, t.PlannedCount(), t.EstimatedMinutes());
        }

        /// <summary>尝试按当前界面值构造配置（不完整时返回 null）</summary>
        SamplerConfig PeekConfig()
        {
            try
            {
                SamplerConfig t = new SamplerConfig();
                t.MinExposure = ParseD(m_txtMinExp.Text);
                t.MaxExposure = ParseD(m_txtMaxExp.Text);
                t.ExposureStep = ParseD(m_txtStepExp.Text);
                t.MinGain = ParseD(m_txtMinGain.Text);
                t.MaxGain = ParseD(m_txtMaxGain.Text);
                t.GainStep = ParseD(m_txtStepGain.Text);
                t.CaptureCountPerCombo = Math.Max(1, (int)ParseD(m_txtCount.Text));
                return t;
            }
            catch { return null; }
        }

        static double ParseD(string s)
        {
            double v;
            if (!double.TryParse((s ?? string.Empty).Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out v))
                throw new FormatException(s);
            return v;
        }

        #endregion

        #region 相机操作

        void RefreshCameras()
        {
            List<CameraInfo> found;
            string msg;
            if (!CameraDevice.Enumerate(out found, out msg))
            {
                UIMessageTip.ShowError(msg);
                Log.Error(msg);
                return;
            }
            m_cameras.Clear();
            m_cameras.AddRange(found);

            // 重建顶部相机列表（仅 序号/Model/Serial，多台时右侧自动出现竖向滚动条）
            m_camList.ClearRows();
            foreach (CameraInfo c in found)
            {
                m_camList.AddRow(new object[]
                {
                    c.Index + 1,
                    c.Model,
                    Clamp(c.SerialNumber, SerialMaxChars)
                });
            }
            Log.Info(string.Format("相机枚举完成：共发现 {0} 台设备", found.Count));
            if (found.Count == 0)
            {
                UIMessageTip.ShowWarning("未发现相机，请确认相机已上电联网、与本机同网段，且已安装 MVS 驱动");
                m_labCamera.Text = "未发现相机";
                ClearCameraDetail();
                return;
            }
            // 优先选中配置里记录的相机
            int select = 0;
            for (int i = 0; i < found.Count; i++)
            {
                if (!string.IsNullOrEmpty(m_config.CameraSerialNumber) && found[i].SerialNumber == m_config.CameraSerialNumber)
                {
                    select = i;
                    break;
                }
            }
            if (m_camList.Rows.Count > 0)
                m_camList.CurrentCell = m_camList.Rows[select].Cells[0];
            OnCameraSelected();
        }

        CameraInfo SelectedCamera()
        {
            int idx = m_camList == null || m_camList.CurrentRow == null ? -1 : m_camList.CurrentRow.Index;
            if (idx < 0 || idx >= m_cameras.Count) return null;
            return m_cameras[idx];
        }

        /// <summary>清空下方相机详情区</summary>
        void ClearCameraDetail()
        {
            for (int i = 0; i < m_detailValues.Length; i++)
            {
                if (m_detailValues[i] != null) m_detailValues[i].Text = "-";
            }
        }

        /// <summary>
        /// 列表选中变化：在下方详情区按 DetailNames 顺序逐行展示
        /// （INDEX/设备名称/物理地址/设备型号/序列号/IP/掩码/网关/厂商/设备版本）。
        /// </summary>
        void OnCameraSelected()
        {
            CameraInfo c = SelectedCamera();
            if (c == null)
            {
                ClearCameraDetail();
                return;
            }
            SetDetail(0, (c.Index + 1).ToString());
            SetDetail(1, c.DeviceName);
            SetDetail(2, c.MacAddress);
            SetDetail(3, c.Model);
            SetDetail(4, Clamp(c.SerialNumber, SerialMaxChars));
            SetDetail(5, c.LinkType == CameraLinkType.GigE ? c.IpAddress : "-");
            SetDetail(6, c.LinkType == CameraLinkType.GigE ? c.SubNetMask : "-");
            SetDetail(7, c.LinkType == CameraLinkType.GigE ? c.Gateway : "-");
            SetDetail(8, c.Manufacturer);
            SetDetail(9, c.DeviceVersion);

            m_labCamera.Text = string.Format("已选：{0}  SN:{1}  {2}",
                c.Model, Clamp(c.SerialNumber, SerialMaxChars), c.DeviceName);
        }

        void SetDetail(int index, string value)
        {
            if (index >= 0 && index < m_detailValues.Length && m_detailValues[index] != null)
                m_detailValues[index].Text = DetailNames[index] + "：" + (string.IsNullOrEmpty(value) ? "-" : value);
        }

        void OpenSelectedCamera()
        {
            CameraInfo c = SelectedCamera();
            if (c == null)
            {
                UIMessageTip.ShowWarning("请先在相机标签页中选择相机");
                return;
            }
            if (m_engine != null && m_engine.IsRunning)
            {
                UIMessageTip.ShowWarning("采样任务运行中，请先停止");
                return;
            }
            if (m_softLive != null && m_softLive.IsRunning)
            {
                UIMessageTip.ShowWarning("持续软触发运行中，请先停止");
                return;
            }
            if (m_device.IsOpen && m_device.Info != null && m_device.Info.SerialNumber == c.SerialNumber)
            {
                UIMessageTip.ShowOk("该相机已处于打开状态");
                return;
            }
            if (m_device.IsOpen) m_device.Close();

            m_btnOpen.Enabled = false;
            Cursor = Cursors.WaitCursor;
            string trigger = m_cmbTrigger.SelectedIndex == 1 ? "Continuous" : "Software";
            string openMsg = string.Empty;
            System.Threading.Tasks.Task.Run(() =>
            {
                bool ok = m_device.Open(c, trigger, out openMsg);
                Action done = () =>
                {
                    Cursor = Cursors.Default;
                    m_btnOpen.Enabled = true;
                    if (!ok)
                    {
                        UIMessageBox.ShowError("打开相机失败：" + openMsg);
                        return;
                    }
                    m_config.CameraSerialNumber = c.SerialNumber;
                    m_config.CameraModel = c.Model;
                    m_labCamera.Text = string.Format("已连接：{0}  SN:{1}  {2}  分辨率 {3}x{4}", c.Model, c.SerialNumber, c.LinkTypeText, m_device.Width, m_device.Height);
                    ReadCameraRange();
                    m_liveTimer.Enabled = trigger == "Continuous";
                    GrabOnceToPreview();
                };
                try { BeginInvoke(done); } catch { }
            });
        }

        void CloseCamera()
        {
            if (m_engine != null && m_engine.IsRunning) StopSampling();
            if (m_softLive != null && m_softLive.IsRunning)
            {
                m_softLive.Stop();
                // 给工作线程一点时间退出取图（最多约 3.5 秒），避免与关设备并发
                WaitSoftLiveExit();
            }
            m_liveTimer.Stop();
            m_device.Close();
            m_labCamera.Text = "相机已关闭";
        }

        void ReadCameraRange()
        {
            if (!m_device.IsOpen)
            {
                UIMessageTip.ShowWarning("请先打开相机");
                return;
            }
            m_device.ReadParameterRanges();
            m_labExpRange.Text = string.Format("曝光允许范围：{0} μs", m_device.ExposureRange);
            m_labGainRange.Text = string.Format("增益允许范围：{0} dB", m_device.GainRange);
            Log.Info(string.Format("相机参数范围：曝光 {0} μs，增益 {1} dB，{2}（像素格式 {3}）",
                m_device.ExposureRange, m_device.GainRange,
                m_device.IsColorCamera ? "彩色相机" : "黑白相机", m_device.CameraPixelFormatText));
            // 通道选择仅对彩色相机开放；黑白相机固定原样灰度输出
            m_cmbChannel.Enabled = m_device.IsColorCamera;
            m_cmbSoftChannel.Enabled = m_device.IsColorCamera;
            if (!m_device.IsColorCamera)
            {
                m_cmbChannel.SelectedIndex = 0;
                m_cmbSoftChannel.SelectedIndex = 0;
                if (m_softLive != null && m_softLive.IsRunning) m_softLive.Channel = ImageChannelMode.Color;
            }
        }

        /// <summary>
        /// 打开存图根目录（运行资料\采样图片）。采样任务运行中时优先打开本次任务子目录，
        /// 便于直接查看正在落盘的图片。四级兜底由 Core.ShellOpen 完成；全部失败时把路径
        /// 复制到剪贴板并提示手动打开，保证按钮始终有可用出路、且不弹系统错误框。
        /// </summary>
        void OpenSaveDir()
        {
            string dir = (m_engine != null && Directory.Exists(m_engine.TaskDirectory))
                ? m_engine.TaskDirectory
                : AppPaths.Info.ImageDirectory;
            OpenDir(dir);
        }

        /// <summary>打开「自定义存图路径」；为空时回退到默认存图路径。</summary>
        void OpenCustomSaveDir()
        {
            string dir = string.IsNullOrWhiteSpace(m_txtCustomSaveDir == null ? string.Empty : m_txtCustomSaveDir.Text)
                ? AppPaths.Info.ImageDirectory
                : m_txtCustomSaveDir.Text.Trim();
            OpenDir(dir);
        }

        void OpenDir(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            }
            catch (Exception ex)
            {
                UIMessageTip.ShowError("存图目录无法访问：" + ex.GetType().Name + "：" + ex.Message);
                Log.Warn("存图目录访问/创建失败：" + dir + " → " + ex.GetType().Name + "：" + ex.Message);
                return;
            }

            string via, lastError;
            if (ShellOpen.OpenFolder(dir, out via, out lastError))
            {
                UIMessageTip.ShowOk("已打开存图路径（" + via + "）");
                return;
            }

            // 全部自动方式失败：退而求其次，把路径复制到剪贴板，指引用户手动打开。
            string clipNote;
            try
            {
                Clipboard.SetText(dir);
                clipNote = "路径已复制到剪贴板，请打开「此电脑/文件资源管理器」，在地址栏粘贴并回车。";
            }
            catch
            {
                clipNote = "请手动打开以下路径：";
            }
            UIMessageTip.ShowWarning("系统拦截了自动打开。" + clipNote, 8000);
            Log.Warn("自动打开存图路径全部失败（" + lastError + "），已走剪贴板兜底：" + dir);
        }

        #endregion

        #region 拍照与采样

        void GrabOnceToPreview()
        {
            if (!m_device.IsOpen) return;
            try
            {
                bool soft = m_cmbTrigger.SelectedIndex != 1;
                GrabResult frame;
                if (m_device.GrabFrame(soft, 2000, out frame))
                {
                    Bitmap bmp = m_device.ToBitmap(frame);
                    if (bmp != null) { ShowPreview(bmp); bmp.Dispose(); }
                    m_device.FreeFrame(frame);
                }
                else Log.Warn("预览取帧失败：" + frame.CodeText);
            }
            catch (Exception ex)
            {
                Log.Warn("预览取帧异常：" + ex.Message);
            }
        }

        void LivePreviewTick()
        {
            if (!m_device.IsOpen || (m_engine != null && m_engine.IsRunning)) return;
            GrabResult frame;
            if (m_device.GrabFrame(false, 80, out frame))
            {
                Bitmap bmp = m_device.ToBitmap(frame);
                if (bmp != null) { ShowPreview(bmp); bmp.Dispose(); }
                m_device.FreeFrame(frame);
            }
        }

        void ShowPreview(Bitmap source)
        {
            Image old = m_preview.Image;
            m_preview.Image = (Image)source.Clone();
            if (old != null) old.Dispose();
        }

        /// <summary>
        /// 单张试拍：以当前下限参数拍 1 张，直接存入固定存图路径下的「试拍」子目录。
        /// </summary>
        void SingleShot()
        {
            if (m_softLive != null && m_softLive.IsRunning)
            {
                UIMessageTip.ShowWarning("持续软触发运行中，请先停止软触发");
                return;
            }
            string msg;
            if (!CollectConfigFromUi(out msg))
            {
                UIMessageBox.ShowWarning(msg);
                return;
            }
            if (!m_device.IsOpen)
            {
                UIMessageTip.ShowWarning("请先打开相机");
                return;
            }
            m_btnSingle.Enabled = false;
            System.Threading.Tasks.Task.Run(() =>
            {
                string info = string.Empty;
                bool okShot = false;
                Bitmap preview = null;
                try
                {
                    string applyMsg;
                    if (!m_device.ApplyParameters(m_config.MinExposure, m_config.MinGain, m_config.ParameterSettleMs, out applyMsg))
                    {
                        info = applyMsg;
                    }
                    else
                    {
                        bool soft = string.Equals(m_config.TriggerMode, "Software", StringComparison.OrdinalIgnoreCase);
                        GrabResult frame;
                        if (m_device.GrabFrame(soft, m_config.GrabTimeoutMs, out frame))
                        {
                            // 存图路径固定为受信任目录（运行资料\采样图片\试拍），直接落盘，无中转环节
                            string dir = Path.Combine(AppPaths.Info.ImageDirectory, "试拍");
                            // 命名规则：YY-MM-DD-HH-MM-SS-曝光-增益
                            string fileName = string.Format("{0}-{1}us-{2}dB{3}",
                                DateTime.Now.ToString("yy-MM-dd-HH-mm-ss"),
                                TrimNum(m_config.MinExposure), TrimNum(m_config.MinGain),
                                PixelTypeHelper.Extension(m_config.ImageFormat));

                            string savedPath;
                            string saveMsg;
                            // 统一走稳健存图：SDK 失败后自动换名再 GDI 兜底。
                            okShot = m_device.SaveFrameRobust(frame, Path.Combine(dir, fileName), m_config.ImageFormat, m_config.JpegQuality, out savedPath, out saveMsg);
                            info = okShot ? "试拍已保存：" + savedPath : "试拍保存失败：" + saveMsg;

                            preview = m_device.ToBitmap(frame);
                            m_device.FreeFrame(frame);
                        }
                        else info = "试拍取图失败：" + frame.CodeText;
                    }
                }
                catch (Exception ex) { info = ex.Message; }
                finally
                {
                    Bitmap p = preview;
                    bool s = okShot;
                    string m = info;
                    Action done = () =>
                    {
                        m_btnSingle.Enabled = true;
                        if (p != null) { ShowPreview(p); p.Dispose(); }
                        if (s) { UIMessageTip.ShowOk("试拍完成"); Log.Info(m); }
                        else UIMessageBox.ShowWarning(m);
                    };
                    try { BeginInvoke(done); } catch { }
                }
            });
        }

        void StartSampling()
        {
            if (m_softLive != null && m_softLive.IsRunning)
            {
                UIMessageTip.ShowWarning("持续软触发运行中，请先停止软触发");
                return;
            }
            string msg;
            if (!CollectConfigFromUi(out msg))
            {
                UIMessageBox.ShowWarning(msg);
                return;
            }
            if (!m_device.IsOpen)
            {
                UIMessageTip.ShowWarning("请先打开相机");
                return;
            }
            m_config.Save();
            m_device.ApplyTriggerMode(m_config.TriggerMode);
            m_liveTimer.Stop();

            m_engine = new SamplerEngine(m_device, m_config);
            m_engine.ProgressChanged += OnEngineProgress;
            m_engine.Finished += OnEngineFinished;
            if (!m_engine.Start(out msg))
            {
                m_engine = null;
                UIMessageBox.ShowWarning(msg);
                return;
            }
            // 启动成功后明确告知本次实际输出目录（= 填写路径\任务名_时间戳），
            // 让「填写路径」与「实际存图路径」的对应关系始终可见、可核对。
            // 引擎侧同时写入日志，点「输出目录」按钮也会直接打开这个真实目录。
            UIMessageTip.ShowOk("本次输出目录：" + m_engine.TaskDirectory);
            m_btnStart.Enabled = false;
            m_btnStop.Enabled = true;
            m_btnSingle.Enabled = false;
            m_btnOpen.Enabled = false;
            m_btnRefresh.Enabled = false;
            m_progress.Value = 0;
        }

        void StopSampling()
        {
            if (m_engine != null) m_engine.Cancel();
            m_btnStop.Enabled = false;
        }

        // ===== VIDI 识别 =====
        VidiRecognitionForm m_vidiForm;

        /// <summary>
        /// 打开 VIDI 识别窗口（单实例）：已打开则激活，不重复创建。
        /// 窗口为非模态，可在采样进行中同时识别已落盘的图片（识别不占用相机）。
        /// </summary>
        void OpenVidiRecognition()
        {
            if (m_vidiForm != null && !m_vidiForm.IsDisposed)
            {
                if (m_vidiForm.WindowState == FormWindowState.Minimized) m_vidiForm.WindowState = FormWindowState.Normal;
                m_vidiForm.Activate();
                return;
            }
            m_vidiForm = new VidiRecognitionForm();
            m_vidiForm.Show(this);
        }

        void OnEngineProgress(SampleProgress p)
        {
            try { BeginInvoke(new Action(() => RenderProgress(p))); } catch { }
        }

        void RenderProgress(SampleProgress p)
        {
            m_progress.Maximum = Math.Max(1, p.Total);
            m_progress.Value = Math.Min(p.Done, m_progress.Maximum);
            m_labProgress.Text = string.Format("{0}  {1}/{2} 张  成功 {3} 失败 {4}  已用 {5:0} 秒  剩余约 {6:0} 秒",
                p.Status, p.Done, p.Total, p.SuccessCount, p.FailCount, p.Elapsed.TotalSeconds, p.Eta.TotalSeconds);
        }

        void OnEngineFinished(bool cancelled)
        {
            try { BeginInvoke(new Action(ResetToolbarAfterTask)); } catch { }
        }

        void ResetToolbarAfterTask()
        {
            m_btnStart.Enabled = true;
            m_btnStop.Enabled = false;
            m_btnSingle.Enabled = true;
            m_btnOpen.Enabled = true;
            m_btnRefresh.Enabled = true;
            m_btnSoftStart.Enabled = true;
            m_liveTimer.Enabled = m_device.IsOpen && m_cmbTrigger.SelectedIndex == 1;
        }

        #endregion

        #region 日志与收尾

        void OnLogPublished(Log.UiLogEntry entry)
        {
            lock (m_logLock)
            {
                if (m_logQueue.Count < 3000) m_logQueue.Enqueue(entry);
            }
        }

        void FlushUi()
        {
            List<Log.UiLogEntry> batch = new List<Log.UiLogEntry>();
            lock (m_logLock)
            {
                while (m_logQueue.Count > 0 && batch.Count < 80) batch.Add(m_logQueue.Dequeue());
            }
            if (batch.Count > 0) AppendLog(batch);

            // 持续软触发状态条刷新（未运行时不动，避免覆盖「已停止」统计）
            if (m_softLive != null && m_softLive.IsRunning && m_labSoftStatus != null)
            {
                SoftTriggerStats st = m_softLive.Snapshot();
                m_labSoftStatus.Text = string.Format("运行中：已采 {0} 帧  失败 {1}  帧率 {2:0.0} fps  当前曝光 {3} μs  增益 {4} dB",
                    st.Frames, st.Errors, st.Fps, Dbl(st.AppliedExposure), Dbl(st.AppliedGain));
            }
        }

        void AppendLog(List<Log.UiLogEntry> entries)
        {
            try
            {
                foreach (Log.UiLogEntry e in entries)
                {
                    if (m_logGrid.Rows.Count >= 500) m_logGrid.Rows.RemoveAt(0);
                    int idx = m_logGrid.AddRow(new object[] { e.Time, e.Level, e.Message });
                    if (idx >= 0 && idx < m_logGrid.Rows.Count)
                    {
                        Color color = Color.FromArgb(30, 60, 120);
                        string lv = (e.Level ?? string.Empty).Trim().ToUpperInvariant();
                        if (lv.StartsWith("ERR") || lv.StartsWith("FAT")) color = Color.Firebrick;
                        else if (lv.StartsWith("WAR")) color = Color.DarkOrange;
                        m_logGrid.Rows[idx].DefaultCellStyle.ForeColor = color;
                    }
                }
                if (m_logGrid.Rows.Count > 0)
                    m_logGrid.FirstDisplayedScrollingRowIndex = m_logGrid.Rows.Count - 1;
            }
            catch { /* 界面刷新失败不影响日志落盘 */ }
        }

        void MainForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (m_softLive != null && m_softLive.IsRunning)
            {
                if (UIMessageBox.ShowAsk("持续软触发正在运行，确定退出吗？（当前帧处理完后停止）") == false)
                {
                    e.Cancel = true;
                    return;
                }
                m_softLive.Stop();
                WaitSoftLiveExit();
            }
            if (m_engine != null && m_engine.IsRunning)
            {
                if (UIMessageBox.ShowAsk("采样任务正在运行，确定退出吗？（当前这张拍完后停止）") == false)
                {
                    e.Cancel = true;
                    return;
                }
                m_engine.Cancel();
                System.Threading.Thread.Sleep(400);
            }
            // 识别窗口若仍开着，先让它走自己的关闭流程（识别中会询问并等待导出完成）
            if (m_vidiForm != null && !m_vidiForm.IsDisposed)
            {
                m_vidiForm.Close();
                if (!m_vidiForm.IsDisposed) { e.Cancel = true; return; }
            }
            Log.UiLogPublished -= OnLogPublished;
            if (m_liveTimer != null) m_liveTimer.Stop();
            if (m_uiTimer != null) m_uiTimer.Stop();
            m_device.Dispose();
            Log.Info("采样工具退出");
        }

        #endregion
    }
}
