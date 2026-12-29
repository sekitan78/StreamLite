using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace StreamLiteApp
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.SetHighDpiMode(HighDpiMode.SystemAware);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }

    internal sealed class ListEntry
    {
        public string Title = "";
        public string Sub = "";
        public string Url = "";
        public string Channel = ""; // twitch channel login, empty for youtube
        public string ThumbUrl = "";
    }

    internal sealed class TwitchConfig
    {
        public string Username = "";
        public string Token = "";
        public string ClientId = "";
        public string CookieBrowser = ""; // "", "firefox", "chrome", "edge"
        public string StartupView = "youtube-home"; // "youtube-home" | "twitch-followed"
    }

    internal sealed class MainForm : Form
    {
        private static readonly Color Bg = Color.FromArgb(24, 24, 27);
        private static readonly Color PanelBg = Color.FromArgb(32, 32, 36);
        private static readonly Color Fg = Color.WhiteSmoke;
        private static readonly Color Muted = Color.FromArgb(170, 170, 175);
        private static readonly Color Accent = Color.FromArgb(145, 70, 255);

        private readonly TextBox searchBox = new TextBox();
        private readonly ComboBox qualityBox = new ComboBox();
        private readonly CheckBox onTopCheck = new CheckBox();
        private readonly CheckBox lowLatencyCheck = new CheckBox();
        private readonly Label listTitle = new Label();
        private readonly ListBox listBox = new ListBox();
        private readonly Panel videoPanel = new Panel();
        private readonly Label videoHint = new Label();
        private readonly Label nowPlayingLabel = new Label();
        private readonly Panel progressBar = new Panel();
        private static readonly Font ListTitleFont = new Font("Yu Gothic UI", 10f, FontStyle.Bold);
        private static readonly Font ListSubFont = new Font("Yu Gothic UI", 8.5f);
        private readonly System.Windows.Forms.Timer progressTimer = new System.Windows.Forms.Timer();
        private double progressPos = -1;
        private double progressDur = -1;
        private DateTime progressShowUntil = DateTime.MinValue;
        private bool progressHover;
        private Form progressOverlay;
        private readonly Label chatTitle = new Label();
        private readonly RichTextBox chatBox = new RichTextBox();
        private readonly TextBox chatInput = new TextBox();
        private readonly Label statusLabel = new Label();
        private TrackBar volumeBar;
        private int currentVolume = 80;
        private bool muted;
        private SplitContainer outerSplit;
        private SplitContainer innerSplit;
        private TableLayoutPanel rootLayout;

        private readonly List<ListEntry> entries = new List<ListEntry>();
        private string listMode = "live"; // live | youtube | favorites
        private TwitchConfig config = new TwitchConfig();
        private Process playerProcess;      // mpv (youtube) or streamlink (twitch)
        private int playbackGen;
        private string ipcPipeName = "";
        private string currentUrl = "";
        private string currentChannel = "";
        private bool paused;

        // chat
        private TcpClient chatClient;
        private StreamWriter chatWriter;
        private readonly object chatLock = new object();
        private CancellationTokenSource chatCts;
        private string chatChannel = "";
        private bool chatAuthed;

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        public MainForm()
        {
            Text = "StreamLite";
            try { using (var iconStream = typeof(MainForm).Assembly.GetManifestResourceStream("StreamLite.ico")) { if (iconStream != null) Icon = new Icon(iconStream); } } catch { }
            Size = new Size(1440, 860);
            MinimumSize = new Size(1080, 620);
            BackColor = Bg;
            ForeColor = Fg;
            Font = new Font("Yu Gothic UI", 10f);
            StartPosition = FormStartPosition.CenterScreen;

            KeyPreview = true;
            KeyDown += OnFormKeyDown;
            progressTimer.Interval = 100;
            int progressTick = 0;
            progressTimer.Tick += (s2, e2) =>
            {
                if (++progressTick % 5 == 0 && playerProcess != null &&
                    (progressHover || DateTime.Now < progressShowUntil || (progressOverlay != null && progressOverlay.Visible)))
                    PollProgress();
                if (progressOverlay != null && videoPanel.IsHandleCreated)
                {
                    var pt = videoPanel.PointToScreen(new Point(0, videoPanel.Height - 6));
                    progressOverlay.Location = pt;
                    progressOverlay.Size = new Size(videoPanel.Width, 6);
                    var cur = Cursor.Position;
                    var vrect = new Rectangle(videoPanel.PointToScreen(Point.Empty), videoPanel.Size);
                    progressHover = cur.X >= vrect.Left && cur.X <= vrect.Right && cur.Y >= vrect.Bottom - 40 && cur.Y <= vrect.Bottom + 20;
                    bool show = progressHover || DateTime.Now < progressShowUntil;
                    bool wantVisible = show && playerProcess != null;
                    if (progressOverlay.Visible != wantVisible)
                    {
                        progressOverlay.Visible = wantVisible;
                        if (wantVisible) progressBar.Invalidate();
                    }
                }
            };
            progressTimer.Start();
            BuildLayout();
            LoadConfig();
            LoadFavoritesIntoList();
            SetStatus("準備完了。左の「フォロー中」か、上の検索から動画を探せます。");
            Shown += async (s, e) =>
            {
                ApplyInitialLayout();
                if (config.StartupView == "twitch-followed") await RefreshLiveListAsync();
                else await RefreshHomeAsync();
                _ = RefreshCookiesInBackgroundAsync(false);
                var cookieTimer = new System.Windows.Forms.Timer { Interval = 60 * 60 * 1000 };
                cookieTimer.Tick += (ts, te) => { _ = RefreshCookiesInBackgroundAsync(false); };
                cookieTimer.Start();
            };
            FormClosing += (s, e) => { StopPlayback(); DisconnectChat(); };
        }

        private Button MakeButton(string text, int width)
        {
            var b = new Button
            {
                Text = text,
                Width = width,
                Height = 34,
                FlatStyle = FlatStyle.Flat,
                BackColor = PanelBg,
                ForeColor = Fg,
                Margin = new Padding(3, 4, 3, 4),
            };
            b.FlatAppearance.BorderColor = Color.FromArgb(70, 70, 76);
            return b;
        }

        private void BuildLayout()
        {
            rootLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                BackColor = Bg,
            };
            rootLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
            rootLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            rootLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
            Controls.Add(rootLayout);

            // ---- top bar ----
            var top = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = PanelBg, WrapContents = true, Padding = new Padding(8, 4, 8, 4) };
            searchBox.Width = 460;
            searchBox.Height = 34;
            searchBox.Font = new Font("Yu Gothic UI", 11f);
            searchBox.BackColor = Bg;
            searchBox.ForeColor = Fg;
            searchBox.BorderStyle = BorderStyle.FixedSingle;
            searchBox.PlaceholderText = "YouTube検索ワード / YouTube・TwitchのURL";
            searchBox.Margin = new Padding(3, 6, 3, 6);
            searchBox.KeyDown += async (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await SearchOrPlayAsync(); }
            };
            top.Controls.Add(searchBox);

            var searchButton = MakeButton("YouTube検索", 120);
            searchButton.BackColor = Color.FromArgb(92, 36, 36);
            searchButton.Click += async (s, e) => await SearchOrPlayAsync();
            top.Controls.Add(searchButton);

            var twitchSearchButton = MakeButton("Twitch検索", 120);
            twitchSearchButton.BackColor = Color.FromArgb(58, 42, 92);
            twitchSearchButton.Click += async (s, e) => await SearchTwitchAsync();
            top.Controls.Add(twitchSearchButton);

            qualityBox.Items.AddRange(new object[] { "720p（推奨）", "480p", "1080p", "最高画質", "音声のみ" });
            qualityBox.SelectedIndex = 0;
            qualityBox.DropDownStyle = ComboBoxStyle.DropDownList;
            qualityBox.Width = 120;
            qualityBox.BackColor = Bg;
            qualityBox.ForeColor = Fg;
            qualityBox.Margin = new Padding(10, 8, 3, 6);
            top.Controls.Add(qualityBox);

            lowLatencyCheck.Text = "低遅延";
            lowLatencyCheck.ForeColor = Fg;
            lowLatencyCheck.Margin = new Padding(8, 12, 3, 6);
            lowLatencyCheck.AutoSize = true;
            top.Controls.Add(lowLatencyCheck);

            onTopCheck.Text = "常に最前面";
            onTopCheck.ForeColor = Fg;
            onTopCheck.Margin = new Padding(8, 12, 3, 6);
            onTopCheck.AutoSize = true;
            onTopCheck.CheckedChanged += (s, e) => TopMost = onTopCheck.Checked;
            top.Controls.Add(onTopCheck);

            var settingsButton = MakeButton("設定", 80);
            settingsButton.Click += (s, e) => ShowSettings();
            top.Controls.Add(settingsButton);

            rootLayout.Controls.Add(top, 0, 0);

            // ---- main area ----
            outerSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                SplitterDistance = 350,
                BackColor = Bg,
            };
            innerSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                SplitterDistance = 700,
                BackColor = Bg,
            };
            outerSplit.SplitterMoved += (s2, e2) => listBox.Invalidate();
            outerSplit.Panel2.Controls.Add(innerSplit);
            rootLayout.Controls.Add(outerSplit, 0, 1);

            // left list
            var leftLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = Bg };
            leftLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 162));
            leftLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            leftLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            leftLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));

            // 一覧の切り替え: Twitch（紫）とYouTube（赤）を分けて表示
            var sourceBar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 5, BackColor = PanelBg, Padding = new Padding(4) };
            sourceBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            sourceBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            sourceBar.RowStyles.Add(new RowStyle(SizeType.Absolute, 20));
            sourceBar.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
            sourceBar.RowStyles.Add(new RowStyle(SizeType.Absolute, 20));
            sourceBar.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
            sourceBar.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));

            Label SourceLabel(string text, Color color) => new Label
            {
                Text = text,
                ForeColor = color,
                Font = new Font("Yu Gothic UI", 9f, FontStyle.Bold),
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.BottomLeft,
                Padding = new Padding(4, 0, 0, 0),
            };
            Button SourceButton(string text, Color back)
            {
                var b = MakeButton(text, 96);
                b.Dock = DockStyle.Fill;
                b.Margin = new Padding(3);
                b.BackColor = back;
                return b;
            }
            var twitchColor = Color.FromArgb(58, 42, 92);
            var youtubeColor = Color.FromArgb(92, 36, 36);

            var twitchLabel = SourceLabel("Twitch", Color.FromArgb(180, 160, 255));
            sourceBar.Controls.Add(twitchLabel, 0, 0);
            sourceBar.SetColumnSpan(twitchLabel, 2);
            var liveButton = SourceButton("フォロー中", twitchColor);
            liveButton.Click += async (s, e) => await RefreshLiveListAsync();
            sourceBar.Controls.Add(liveButton, 0, 1);
            sourceBar.SetColumnSpan(liveButton, 2);

            var youtubeLabel = SourceLabel("YouTube", Color.FromArgb(255, 160, 160));
            sourceBar.Controls.Add(youtubeLabel, 0, 2);
            sourceBar.SetColumnSpan(youtubeLabel, 2);
            var homeButton = SourceButton("ホーム", youtubeColor);
            homeButton.Click += async (s, e) => await RefreshHomeAsync();
            sourceBar.Controls.Add(homeButton, 0, 3);
            var subsButton = SourceButton("登録ch", youtubeColor);
            subsButton.Click += async (s, e) => await RefreshSubscriptionsAsync();
            sourceBar.Controls.Add(subsButton, 1, 3);
            var relatedButton = SourceButton("関連動画", youtubeColor);
            relatedButton.Click += async (s, e) => await RefreshRelatedAsync();
            sourceBar.Controls.Add(relatedButton, 0, 4);
            var favButton = SourceButton("お気に入り", PanelBg);
            favButton.Click += (s, e) => LoadFavoritesIntoList();
            sourceBar.Controls.Add(favButton, 1, 4);
            leftLayout.Controls.Add(sourceBar, 0, 0);
            listTitle.Dock = DockStyle.Fill;
            listTitle.AutoEllipsis = true;
            listTitle.TextAlign = ContentAlignment.MiddleLeft;
            listTitle.Text = "フォロー中の配信中";
            listTitle.ForeColor = Fg;
            listTitle.Font = new Font("Yu Gothic UI", 11f, FontStyle.Bold);
            listTitle.Padding = new Padding(10, 6, 0, 0);
            leftLayout.Controls.Add(listTitle, 0, 1);

            listBox.Dock = DockStyle.Fill;
            listBox.BackColor = Bg;
            listBox.ForeColor = Fg;
            listBox.BorderStyle = BorderStyle.None;
            listBox.DrawMode = DrawMode.OwnerDrawFixed;
            listBox.HorizontalScrollbar = false;
            listBox.ItemHeight = 92;
            listBox.DrawItem += DrawListItem;
            // リサイズ時の描き残し防止にダブルバッファを有効化
            typeof(Control).GetProperty("DoubleBuffered",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?.SetValue(listBox, true);
            listBox.DoubleClick += (s, e) => PlaySelected();
            listBox.SelectedIndexChanged += (s, e) => PrefetchSelected();
            listBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) PlaySelected(); };
            leftLayout.Controls.Add(listBox, 0, 2);

            var leftButtons = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = PanelBg, Padding = new Padding(6, 3, 6, 3) };
            var playButton = MakeButton("再生", 90);
            playButton.Click += (s, e) => PlaySelected();
            leftButtons.Controls.Add(playButton);
            var addFavButton = MakeButton("お気に入りに追加", 150);
            addFavButton.Click += (s, e) => AddFavorite();
            leftButtons.Controls.Add(addFavButton);
            var removeFavButton = MakeButton("削除", 70);
            removeFavButton.Click += (s, e) => RemoveFavorite();
            leftButtons.Controls.Add(removeFavButton);
            leftLayout.Controls.Add(leftButtons, 0, 3);
            outerSplit.Panel1.Controls.Add(leftLayout);

            // center video
            var centerLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Bg };
            centerLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            centerLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            centerLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
            videoPanel.Dock = DockStyle.Fill;
            videoPanel.BackColor = Color.Black;
            videoHint.Text = "左の一覧をダブルクリック、または上の検索から再生できます";
            videoHint.ForeColor = Muted;
            videoHint.Dock = DockStyle.Fill;
            videoHint.TextAlign = ContentAlignment.MiddleCenter;
            videoHint.Font = new Font("Yu Gothic UI", 12f);
            videoPanel.Controls.Add(videoHint);
            centerLayout.Controls.Add(videoPanel, 0, 0);

            nowPlayingLabel.Dock = DockStyle.Fill;
            nowPlayingLabel.TextAlign = ContentAlignment.MiddleLeft;
            nowPlayingLabel.ForeColor = Fg;
            nowPlayingLabel.Padding = new Padding(10, 6, 0, 0);
            nowPlayingLabel.AutoEllipsis = true;
            progressBar.Height = 6;
            progressBar.Margin = new Padding(0);
            progressBar.BackColor = Color.FromArgb(90, 90, 98);
            progressBar.Cursor = Cursors.Hand;
            progressBar.Paint += (s2, e2) =>
            {
                bool show = progressHover || DateTime.Now < progressShowUntil;
                using (var bg = new SolidBrush(Color.Black))
                    e2.Graphics.FillRectangle(bg, 0, 0, progressBar.Width, progressBar.Height);
                if (!show) return;
                using (var track = new SolidBrush(Color.FromArgb(90, 90, 90, 98)))
                    e2.Graphics.FillRectangle(track, 0, 0, progressBar.Width, progressBar.Height);
                if (progressDur > 0 && progressPos >= 0)
                {
                    int w = (int)(progressBar.Width * Math.Min(1.0, progressPos / progressDur));
                    var c = currentUrl.Contains("twitch.tv") ? Accent : Color.FromArgb(230, 50, 50);
                    using (var brush = new SolidBrush(Color.FromArgb(170, c)))
                        e2.Graphics.FillRectangle(brush, 0, 0, w, progressBar.Height);
                }
            };
            progressBar.MouseDown += (s2, e2) =>
            {
                if (progressDur > 0 && progressBar.Width > 0)
                {
                    SendIpc("[\"seek\"," + (progressDur * e2.X / progressBar.Width).ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + ",\"absolute\"]");
                    progressShowUntil = DateTime.Now.AddSeconds(2);
                    Activate();
                }
            };
            progressOverlay = new Form
            {
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                BackColor = Color.Black,
                MinimumSize = new Size(0, 0),
                MaximumSize = new Size(10000, 6),
                ClientSize = new Size(100, 6),
            };
            progressBar.Dock = DockStyle.Fill;
            foreach (var ctl in new Control[] { progressOverlay, progressBar })
            {
                try
                {
                    typeof(Control).GetProperty("DoubleBuffered",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                        .SetValue(ctl, true);
                }
                catch { }
            }
            progressOverlay.Controls.Add(progressBar);
            progressOverlay.KeyPreview = true;
            progressOverlay.KeyDown += (s2, e2) =>
            {
                if (e2.KeyCode == Keys.Left) { Seek(e2.Shift ? -60 : -10); e2.Handled = true; }
                else if (e2.KeyCode == Keys.Right) { Seek(e2.Shift ? 60 : 10); e2.Handled = true; }
                else if (e2.KeyCode == Keys.Up) { SetVolume(currentVolume + 5); e2.Handled = true; }
                else if (e2.KeyCode == Keys.Down) { SetVolume(currentVolume - 5); e2.Handled = true; }
                else if (e2.KeyCode == Keys.Space) { TogglePause(); e2.Handled = true; e2.SuppressKeyPress = true; }
            };
            progressOverlay.Show(this);
            centerLayout.Controls.Add(nowPlayingLabel, 0, 1);

            var controls = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = PanelBg, Padding = new Padding(6, 3, 6, 3) };
            var pauseButton = MakeButton("一時停止 / 再生", 150);
            pauseButton.Click += (s, e) => TogglePause();
            controls.Controls.Add(pauseButton);
            var backButton = MakeButton("-10秒", 80);
            backButton.Click += (s, e) => Seek(-10);
            controls.Controls.Add(backButton);
            var fwdButton = MakeButton("+10秒", 80);
            fwdButton.Click += (s, e) => Seek(10);
            controls.Controls.Add(fwdButton);
            var stopButton = MakeButton("停止", 80);
            stopButton.Click += (s, e) => { StopPlayback(); CloseChatUi(); nowPlayingLabel.Text = ""; videoHint.Visible = true; };
            controls.Controls.Add(stopButton);
            var wideButton = MakeButton("映像を広げる", 130);
            wideButton.Click += (s, e) => ToggleWide();
            controls.Controls.Add(wideButton);
            var volLabel = new Label { Text = "音量", ForeColor = Fg, AutoSize = true, Margin = new Padding(14, 12, 0, 0) };
            controls.Controls.Add(volLabel);
            volumeBar = new TrackBar { Minimum = 0, Maximum = 100, Value = 80, Width = 140, TickStyle = TickStyle.None, Margin = new Padding(0, 6, 0, 0) };
            volumeBar.Scroll += (s, e) => SetVolume(volumeBar.Value);
            controls.Controls.Add(volumeBar);
            var muteButton = MakeButton("ミュート", 90);
            muteButton.Click += (s, e) => ToggleMute();
            controls.Controls.Add(muteButton);
            centerLayout.Controls.Add(controls, 0, 2);
            innerSplit.Panel1.Controls.Add(centerLayout);

            // right chat
            var chatLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Bg };
            chatLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            chatLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            chatLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
            chatTitle.Dock = DockStyle.Fill;
            chatTitle.AutoEllipsis = true;
            chatTitle.TextAlign = ContentAlignment.MiddleLeft;
            chatTitle.Text = "Twitchチャット";
            chatTitle.ForeColor = Fg;
            chatTitle.Font = new Font("Yu Gothic UI", 11f, FontStyle.Bold);
            chatTitle.Padding = new Padding(10, 6, 0, 0);
            chatLayout.Controls.Add(chatTitle, 0, 0);

            chatBox.Dock = DockStyle.Fill;
            chatBox.ReadOnly = true;
            chatBox.BackColor = Bg;
            chatBox.ForeColor = Fg;
            chatBox.BorderStyle = BorderStyle.None;
            chatBox.DetectUrls = false;
            chatBox.Font = new Font("Yu Gothic UI", 10f);
            chatLayout.Controls.Add(chatBox, 0, 1);

            var chatBar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = PanelBg, Padding = new Padding(6, 5, 6, 5) };
            chatBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            chatBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86));
            chatInput.Dock = DockStyle.Fill;
            chatInput.BackColor = Bg;
            chatInput.ForeColor = Fg;
            chatInput.BorderStyle = BorderStyle.FixedSingle;
            chatInput.PlaceholderText = "Twitch配信の再生中のみ投稿できます";
            chatInput.Enabled = false;
            chatInput.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; SendChat(); }
            };
            chatBar.Controls.Add(chatInput, 0, 0);
            var sendButton = MakeButton("投稿", 80);
            sendButton.Dock = DockStyle.Fill;
            sendButton.Click += (s, e) => SendChat();
            chatBar.Controls.Add(sendButton, 1, 0);
            chatLayout.Controls.Add(chatBar, 0, 2);
            innerSplit.Panel2.Controls.Add(chatLayout);

            // ---- status ----
            statusLabel.Dock = DockStyle.Fill;
            statusLabel.AutoEllipsis = true;
            statusLabel.TextAlign = ContentAlignment.MiddleLeft;
            statusLabel.ForeColor = Muted;
            statusLabel.Padding = new Padding(10, 4, 0, 0);
            statusLabel.BackColor = PanelBg;
            rootLayout.Controls.Add(statusLabel, 0, 2);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            // 矢印キーはダイアログ移動として処理されKeyDownに来ないため、ここで捕捉する
            if (!(ActiveControl is TextBox) && !(ActiveControl is ComboBox))
            {
                var code = keyData & Keys.KeyCode;
                bool shift = (keyData & Keys.Shift) != 0;
                if (code == Keys.Left) { Seek(shift ? -60 : -10); return true; }
                if (code == Keys.Right) { Seek(shift ? 60 : 10); return true; }
                if (code == Keys.Up && !(ActiveControl is ListBox)) { SetVolume(currentVolume + 5); return true; }
                if (code == Keys.Down && !(ActiveControl is ListBox)) { SetVolume(currentVolume - 5); return true; }
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void PollProgress()
        {
            if (string.IsNullOrEmpty(ipcPipeName) || playerProcess == null) return;
            var pipeName = ipcPipeName;
            Task.Run(() =>
            {
                try
                {
                    using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
                    {
                        pipe.Connect(300);
                        var req = Encoding.UTF8.GetBytes("{\"command\":[\"get_property\",\"time-pos\"],\"request_id\":1}\n{\"command\":[\"get_property\",\"duration\"],\"request_id\":2}\n");
                        pipe.Write(req, 0, req.Length);
                        pipe.Flush();
                        double pos = -1, dur = -1;
                        var buf = new byte[4096];
                        var sb = new StringBuilder();
                        using (var cts = new CancellationTokenSource(600))
                        {
                            try
                            {
                                int n;
                                while ((n = pipe.ReadAsync(buf, 0, buf.Length, cts.Token).GetAwaiter().GetResult()) > 0)
                                {
                                    sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                                    if (sb.ToString().Contains("\"request_id\":2")) break;
                                }
                            }
                            catch { }
                        }
                        foreach (var line in sb.ToString().Split('\n'))
                        {
                            if (!line.Contains("\"error\":\"success\"")) continue;
                            var m = System.Text.RegularExpressions.Regex.Match(line, "\"data\":([0-9.]+)");
                            if (!m.Success) continue;
                            double v = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                            if (line.Contains("\"request_id\":1")) pos = v;
                            else if (line.Contains("\"request_id\":2")) dur = v;
                        }
                        BeginInvoke((Action)(() =>
                        {
                            if (Math.Abs(pos - progressPos) > 0.01 || Math.Abs(dur - progressDur) > 0.01)
                            {
                                progressPos = pos; progressDur = dur;
                                progressBar.Invalidate();
                            }
                        }));
                    }
                }
                catch { }
            });
        }

        private void OnFormKeyDown(object sender, KeyEventArgs e)
        {
            // 入力欄・コンボボックス操作中は通常のキー入力を優先
            if (ActiveControl is TextBox || ActiveControl is ComboBox) return;
            if (e.KeyCode == Keys.Space)
            {
                TogglePause();
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Left)
            {
                Seek(e.Shift ? -60 : -10);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Right)
            {
                Seek(e.Shift ? 60 : 10);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Up && !(ActiveControl is ListBox))
            {
                SetVolume(currentVolume + 5);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Down && !(ActiveControl is ListBox))
            {
                SetVolume(currentVolume - 5);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.M)
            {
                ToggleMute();
                e.Handled = true;
            }
        }

        private void ApplyInitialLayout()
        {
            try
            {
                // 左一覧320 / 右チャット320 / 残り全部を再生画面に
                int total = outerSplit.Width;
                if (total > 900)
                    outerSplit.SplitterDistance = 320;
                int inner = innerSplit.Width;
                if (inner > 700)
                    innerSplit.SplitterDistance = inner - 320;
                innerSplit.Panel2Collapsed = true;
            }
            catch { }
        }

        private bool wideMode;
        private void ToggleWide()
        {
            wideMode = !wideMode;
            outerSplit.Panel1Collapsed = wideMode;
            innerSplit.Panel2Collapsed = wideMode || string.IsNullOrEmpty(chatChannel);
        }

        private void SetStatus(string text)
        {
            if (InvokeRequired) { BeginInvoke(new Action(() => SetStatus(text))); return; }
            statusLabel.Text = text;
        }

        private void DrawListItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= entries.Count) return;
            var entry = entries[e.Index];
            bool selected = (e.State & DrawItemState.Selected) != 0;
            bool isTwitch = (entry.Url ?? "").Contains("twitch.tv");
            var selectedColor = isTwitch ? Color.FromArgb(62, 44, 92) : Color.FromArgb(92, 36, 36);
            e.Graphics.SetClip(e.Bounds);
            using (var bg = new SolidBrush(selected ? selectedColor : Bg))
                e.Graphics.FillRectangle(bg, e.Bounds);
            {
                var titleFont = ListTitleFont;
                var subFont = ListSubFont;
                int textX = e.Bounds.X + 10;
                var thumb = GetThumbnail(entry, e.Index);
                if (thumb != null)
                {
                    e.Graphics.DrawImage(thumb, e.Bounds.X + 8, e.Bounds.Y + 10, 128, 72);
                    textX = e.Bounds.X + 146;
                }
                else if (!string.IsNullOrEmpty(entry.ThumbUrl) || (entry.Url ?? "").Contains("v="))
                {
                    using (var ph = new SolidBrush(PanelBg))
                        e.Graphics.FillRectangle(ph, e.Bounds.X + 8, e.Bounds.Y + 10, 128, 72);
                    textX = e.Bounds.X + 146;
                }
                var titleRect = new Rectangle(textX, e.Bounds.Y + 5, e.Bounds.Right - textX - 6, 58);
                var subRect = new Rectangle(textX, e.Bounds.Y + 69, e.Bounds.Right - textX - 6, 18);
                // 省略記号付き描画は文字が二重に描かれるため、自前で折り返し・省略する
                TextRenderer.DrawText(e.Graphics, WrapText(entry.Title, titleFont, titleRect.Width, 3),
                    titleFont, titleRect, Fg, TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(e.Graphics, WrapText(entry.Sub, subFont, subRect.Width, 1),
                    subFont, subRect, Muted, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            }
        }

        private readonly Dictionary<string, string> wrapCache = new Dictionary<string, string>();

        // 指定幅・行数に収まるよう折り返し、超える分は末尾を…にする
        private string WrapText(string text, Font font, int width, int maxLines)
        {
            if (string.IsNullOrEmpty(text) || width <= 10) return text ?? "";
            string key = width + "|" + maxLines + "|" + font.Size + "|" + text;
            lock (wrapCache)
            {
                if (wrapCache.TryGetValue(key, out var cached)) return cached;
            }
            var lines = new List<string>();
            string rest = text.Replace("\r", " ").Replace("\n", " ");
            while (rest.Length > 0 && lines.Count < maxLines)
            {
                if (TextRenderer.MeasureText(rest, font).Width <= width)
                {
                    lines.Add(rest);
                    rest = "";
                    break;
                }
                int fit = 1;
                while (fit < rest.Length &&
                       TextRenderer.MeasureText(rest.Substring(0, fit + 1), font).Width <= width)
                    fit++;
                if (lines.Count == maxLines - 1)
                {
                    string last = rest.Substring(0, fit);
                    while (last.Length > 0 &&
                           TextRenderer.MeasureText(last + "…", font).Width > width)
                        last = last.Substring(0, last.Length - 1);
                    lines.Add(last + "…");
                    rest = "";
                }
                else
                {
                    lines.Add(rest.Substring(0, fit));
                    rest = rest.Substring(fit).TrimStart();
                }
            }
            string result = string.Join("\n", lines);
            lock (wrapCache)
            {
                if (wrapCache.Count > 500) wrapCache.Clear();
                wrapCache[key] = result;
            }
            return result;
        }

        private readonly Dictionary<string, Image> thumbCache = new Dictionary<string, Image>();
        private readonly HashSet<string> thumbLoading = new HashSet<string>();

        private Image GetThumbnail(ListEntry entry, int index)
        {
            string url = entry.ThumbUrl;
            if (string.IsNullOrEmpty(url))
            {
                var m = Regex.Match(entry.Url ?? "", @"[?&]v=([A-Za-z0-9_-]{6,})");
                if (m.Success) url = "https://i.ytimg.com/vi/" + m.Groups[1].Value + "/mqdefault.jpg";
            }
            if (string.IsNullOrEmpty(url)) return null;
            lock (thumbCache)
            {
                if (thumbCache.TryGetValue(url, out var img)) return img;
                if (!thumbLoading.Add(url)) return null;
            }
            Task.Run(async () =>
            {
                try
                {
                    byte[] bytes = await Http.GetByteArrayAsync(url);
                    using (var ms = new MemoryStream(bytes))
                    using (var src = Image.FromStream(ms))
                    {
                        var bmp = new Bitmap(128, 72);
                        using (var g = Graphics.FromImage(bmp))
                            g.DrawImage(src, 0, 0, 128, 72);
                        lock (thumbCache) thumbCache[url] = bmp;
                    }
                    BeginInvoke(new Action(() => listBox.Invalidate()));
                }
                catch { }
                finally { lock (thumbCache) thumbLoading.Remove(url); }
            });
            return null;
        }

        private void SetEntries(string mode, string title, List<ListEntry> newEntries)
        {
            lock (wrapCache) wrapCache.Clear();
            lock (thumbCache)
            {
                foreach (var img in thumbCache.Values) img.Dispose();
                thumbCache.Clear();
                thumbLoading.Clear();
            }
            listMode = mode;
            listTitle.Text = title;
            entries.Clear();
            entries.AddRange(newEntries);
            listBox.BeginUpdate();
            listBox.Items.Clear();
            foreach (var entry in entries) listBox.Items.Add(entry.Title);
            listBox.EndUpdate();
        }

        // ---------- tools ----------
        private static string ResolveTool(string name)
        {
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                var candidate = Path.Combine(dir.Trim(), name + ".exe");
                if (File.Exists(candidate)) return candidate;
            }
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var fallbacks = new List<string>();
            if (name == "mpv")
            {
                fallbacks.Add(Path.Combine(programFiles, "MPV Player", "mpv.exe"));
                fallbacks.Add(Path.Combine(local, "Programs", "mpv", "mpv.exe"));
                fallbacks.AddRange(GlobOne(Path.Combine(local, "Microsoft", "WinGet", "Packages"), "shinchiro.mpv*", "mpv.exe"));
            }
            else if (name == "streamlink")
            {
                fallbacks.Add(Path.Combine(local, "Programs", "Streamlink", "bin", "streamlink.exe"));
            }
            else if (name == "yt-dlp")
            {
                fallbacks.AddRange(GlobOne(Path.Combine(local, "Microsoft", "WinGet", "Packages"), "yt-dlp.yt-dlp*", "yt-dlp.exe"));
            }
            foreach (var f in fallbacks) if (File.Exists(f)) return f;
            return null;
        }

        private static IEnumerable<string> GlobOne(string baseDir, string pattern, string file)
        {
            if (!Directory.Exists(baseDir)) yield break;
            foreach (var dir in Directory.GetDirectories(baseDir, pattern))
                yield return Path.Combine(dir, file);
        }

        // ---------- playback ----------
        private string QualityHeight()
        {
            switch (qualityBox.SelectedIndex)
            {
                case 1: return "480";
                case 2: return "1080";
                case 3: return "2160";
                default: return "720";
            }
        }

        private string MpvCommonArgs()
        {
            try { Directory.CreateDirectory(DataDir); } catch { }
            return "--wid=" + videoPanel.Handle.ToInt64()
                + " --log-file=\"" + Path.Combine(DataDir, "mpv.log") + "\"" 
                + " --input-ipc-server=\\\\.\\pipe\\" + ipcPipeName
                + " --hwdec=auto --vd-lavc-threads=4 --force-seekable=yes --hr-seek=yes"
                + " --demuxer-max-bytes=64MiB --demuxer-max-back-bytes=16MiB --demuxer-readahead-secs=20"
                + " --scale=bilinear --cscale=bilinear --dscale=bilinear"
                + " --force-window=yes --keep-open=no --volume=" + currentVolume + (muted ? " --mute=yes" : "");
        }


        // ---------- YouTube再生の高速化（選択時に先読み） ----------
        private readonly Dictionary<string, string[]> streamCache = new Dictionary<string, string[]>();
        private string prefetchingUrl = "";

        private string YouTubeFormat()
        {
            if (qualityBox.SelectedIndex == 4)
                return "bestaudio[acodec^=mp4a]/bestaudio";
            string h = QualityHeight();
            return "bestvideo[height<=" + h + "][vcodec^=avc1]+bestaudio[acodec^=mp4a]/bestvideo[height<=" + h + "]+bestaudio/best[height<=" + h + "]";
        }

        private void PrefetchSelected()
        {
            int i = listBox.SelectedIndex;
            if (i < 0 || i >= entries.Count) return;
            var entry = entries[i];
            if (!string.IsNullOrEmpty(entry.Channel)) return; // Twitchは対象外
            if (!entry.Url.Contains("youtube.com/watch")) return;
            string key = entry.Url + "|" + qualityBox.SelectedIndex;
            lock (streamCache) { if (streamCache.ContainsKey(key)) return; }
            if (prefetchingUrl == key) return;
            prefetchingUrl = key;
            string url = entry.Url;
            string format = YouTubeFormat();
            Task.Run(async () =>
            {
                try
                {
                    // すぐ再生に移った場合は無駄打ちを避けるため少し待つ
                    await Task.Delay(250);
                    string ytdlp = ResolveTool("yt-dlp");
                    if (ytdlp == null) return;
                    var psi = new ProcessStartInfo
                    {
                        FileName = ytdlp,
                        Arguments = "-g --no-warnings " + CookiesArg + "-f \"" + format + "\" \"" + url + "\"",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        StandardOutputEncoding = Encoding.UTF8,
                    };
                    using (var proc = Process.Start(psi))
                    {
                        string output = await proc.StandardOutput.ReadToEndAsync();
                        await Task.Run(() => proc.WaitForExit(15000));
                        var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        if (lines.Length >= 1 && lines[0].StartsWith("http"))
                        {
                            lock (streamCache)
                            {
                                if (streamCache.Count > 20) streamCache.Clear();
                                streamCache[key] = lines;
                            }
                        }
                    }
                }
                catch { }
                finally
                {
                    if (prefetchingUrl == key) prefetchingUrl = "";
                }
            });
        }

        private void PlayEntry(ListEntry entry)
        {
            if (entry == null) return;
            if (!string.IsNullOrEmpty(entry.Channel))
                PlayTwitch(entry.Channel, entry.Title);
            else if (IsPlaylistUrl(entry.Url))
                _ = ExpandPlaylistAsync(entry.Url, entry.Title);
            else
                PlayYouTube(entry.Url, entry.Title);
        }

        private static bool IsPlaylistUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return false;
            if (url.Contains("/playlist?")) return true;
            return url.Contains("list=") && !url.Contains("v=");
        }

        // 再生リストの中身を一覧に展開する。展開後の再生は終わると自動で次へ進む。
        private async Task ExpandPlaylistAsync(string url, string title)
        {
            await FetchYouTubeListAsync(
                "--playlist-end 200 \"" + url.Replace("\"", "") + "\"",
                "再生リスト: " + title,
                "再生リストを読み込んでいます...",
                "playlist");
        }

        private void PlaySelected()
        {
            int i = listBox.SelectedIndex;
            if (i >= 0 && i < entries.Count) PlayEntry(entries[i]);
        }

        private void PlayYouTube(string url, string title)
        {
            string mpv = ResolveTool("mpv");
            if (mpv == null) { SetStatus("mpvが見つかりません。winget install shinchiro.mpv で入れてください。"); return; }
            StopPlayback();
            ipcPipeName = "streamlite-" + Guid.NewGuid().ToString("N").Substring(0, 12);
            string format;
            if (qualityBox.SelectedIndex == 4)
                format = "bestaudio[acodec^=mp4a]/bestaudio";
            else
            {
                string h = QualityHeight();
                format = "bestvideo[height<=" + h + "][vcodec^=avc1]+bestaudio[acodec^=mp4a]/bestvideo[height<=" + h + "]+bestaudio/best[height<=" + h + "]";
            }
            string args;
            string cacheKey = url + "|" + qualityBox.SelectedIndex;
            string[] cached = null;
            lock (streamCache) { streamCache.TryGetValue(cacheKey, out cached); }
            if (cached != null && cached.Length >= 1)
            {
                // 先読み済み: yt-dlpの解析を飛ばして直接再生
                args = MpvCommonArgs()
                    + (cached.Length >= 2 ? " --audio-file=\"" + cached[1] + "\"" : "")
                    + " \"" + cached[0] + "\"";
            }
            else
            {
                string cookies = !string.IsNullOrEmpty(config.CookieBrowser)
                    ? " --ytdl-raw-options=\"cookies-from-browser=" + config.CookieBrowser + "\""
                    : HasCookies ? " --ytdl-raw-options=\"cookies=" + CookiesPath + "\"" : "";
                args = MpvCommonArgs() + cookies + " --ytdl-format=\"" + format + "\" \"" + url + "\"";
            }
            StartPlayer(mpv, args);
            CloseChatUi();
            currentUrl = url;
            currentChannel = "";
            var idMatch = Regex.Match(url, @"(?:v=|youtu\.be/|/shorts/|/live/)([A-Za-z0-9_-]{6,})");
            currentVideoId = idMatch.Success ? idMatch.Groups[1].Value : "";
            nowPlayingLabel.Text = "再生中: " + title;
            SetStatus("YouTubeを再生しています。");
            int gen = playbackGen;
            ScheduleMarkWatched(url, gen);
            MonitorPlaybackEnd(gen);
        }

        // 30秒以上再生が続いたら視聴履歴に記録する（ホームのおすすめに反映させる）
        private void ScheduleMarkWatched(string url, int gen)
        {
            if (!HasCookies && string.IsNullOrEmpty(config.CookieBrowser)) return;
            string watchUrl = Regex.Replace(url, @"[?&]list=[^&]*", "");
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(30000);
                    if (gen != playbackGen) return;
                    string ytdlp = ResolveTool("yt-dlp");
                    if (ytdlp == null) return;
                    var psi = new ProcessStartInfo
                    {
                        FileName = ytdlp,
                        Arguments = "--skip-download --mark-watched --no-warnings " + CookiesArg + "\"" + watchUrl + "\"",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    };
                    using (var proc = Process.Start(psi)) proc.WaitForExit(30000);
                }
                catch { }
            });
        }

        // 再生終了を検知し、再生リスト表示中なら次の動画へ自動で進む
        private void MonitorPlaybackEnd(int gen)
        {
            var proc = playerProcess;
            if (proc == null) return;
            Task.Run(() =>
            {
                try { proc.WaitForExit(); } catch { return; }
                if (gen != playbackGen) return;
                BeginInvoke(new Action(() =>
                {
                    if (gen != playbackGen) return;
                    if (listMode == "playlist")
                    {
                        int next = listBox.SelectedIndex + 1;
                        if (next >= 0 && next < entries.Count)
                        {
                            listBox.SelectedIndex = next;
                            PlayEntry(entries[next]);
                            return;
                        }
                    }
                    nowPlayingLabel.Text = "";
                    videoHint.Visible = true;
                    SetStatus("再生が終わりました。");
                }));
            });
        }

        private void PlayTwitch(string channel, string title)
        {
            string streamlink = ResolveTool("streamlink");
            string mpv = ResolveTool("mpv");
            if (streamlink == null || mpv == null) { SetStatus("streamlink / mpvが見つかりません。"); return; }
            StopPlayback();
            ipcPipeName = "streamlite-" + Guid.NewGuid().ToString("N").Substring(0, 12);
            string quality;
            switch (qualityBox.SelectedIndex)
            {
                case 1: quality = "480p,best"; break;
                case 2: quality = "1080p60,1080p,best"; break;
                case 3: quality = "best"; break;
                case 4: quality = "audio_only"; break;
                default: quality = "720p60,720p,best"; break;
            }
            string url = "https://www.twitch.tv/" + channel;
            string args = "--player \"" + mpv + "\" --player-args=\"" + MpvCommonArgs() + "\""
                + (lowLatencyCheck.Checked ? " --twitch-low-latency" : "")
                + " " + url + " " + quality;
            StartPlayer(streamlink, args);
            currentUrl = url;
            currentChannel = channel;
            currentVideoId = "";
            nowPlayingLabel.Text = "再生中: " + title;
            SetStatus("Twitchを再生しています。");
            ConnectChat(channel);
        }

        private void StartPlayer(string exe, string args)
        {
            videoHint.Visible = false;
            paused = false;
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            try
            {
                playerProcess = Process.Start(psi);
            }
            catch (Exception ex)
            {
                SetStatus("再生を開始できませんでした: " + ex.Message);
            }
        }

        private void StopPlayback()
        {
            playbackGen++;
            SendIpc("[\"quit\"]");
            if (playerProcess != null)
            {
                try
                {
                    if (!playerProcess.HasExited)
                    {
                        playerProcess.WaitForExit(600);
                        if (!playerProcess.HasExited) playerProcess.Kill(true);
                    }
                }
                catch { }
                playerProcess.Dispose();
                playerProcess = null;
            }
            // Streamlink経由だとmpvが子プロセスとして残り、埋め込み先を占有して
            // 次の再生が固まるため、残ったmpvを確実に終了させる
            foreach (var mpv in Process.GetProcessesByName("mpv"))
            {
                try
                {
                    if (!mpv.HasExited)
                    {
                        mpv.Kill(true);
                        mpv.WaitForExit(1500);
                    }
                }
                catch { }
                mpv.Dispose();
            }
            ipcPipeName = "";
        }

        private void SendIpc(string commandJson)
        {
            if (string.IsNullOrEmpty(ipcPipeName)) return;
            Task.Run(() =>
            {
                try
                {
                    using (var pipe = new NamedPipeClientStream(".", ipcPipeName, PipeDirection.Out))
                    {
                        pipe.Connect(500);
                        var bytes = Encoding.UTF8.GetBytes("{\"command\":" + commandJson + "}\n");
                        pipe.Write(bytes, 0, bytes.Length);
                        pipe.Flush();
                    }
                }
                catch { }
            });
        }

        private void TogglePause()
        {
            paused = !paused;
            SendIpc("[\"cycle\",\"pause\"]");
            SetStatus(paused ? "一時停止中" : "再生中");
        }

        private void SetVolume(int value)
        {
            currentVolume = Math.Max(0, Math.Min(100, value));
            muted = false;
            if (volumeBar != null && volumeBar.Value != currentVolume)
                volumeBar.Value = currentVolume;
            SendIpc("[\"set_property\",\"mute\",false]");
            SendIpc("[\"set_property\",\"volume\"," + currentVolume + "]");
            SetStatus("音量: " + currentVolume);
        }

        private void ToggleMute()
        {
            muted = !muted;
            SendIpc("[\"set_property\",\"mute\"," + (muted ? "true" : "false") + "]");
            SetStatus(muted ? "ミュート中" : "音量: " + currentVolume);
        }

        private void Seek(int seconds)
        {
            SendIpc("[\"seek\"," + seconds + ",\"relative\"]");
            progressShowUntil = DateTime.Now.AddSeconds(2);
            progressBar.Invalidate();
        }

        private void PlayTwitchFromSearchBox()
        {
            string text = searchBox.Text.Trim();
            var m = Regex.Match(text, @"twitch\.tv/([A-Za-z0-9_]+)");
            string channel = m.Success ? m.Groups[1].Value.ToLower() : text.ToLower();
            if (!Regex.IsMatch(channel, "^[a-z0-9_]+$"))
            {
                SetStatus("Twitchチャンネル名を入力してください。");
                return;
            }
            PlayTwitch(channel, channel);
        }

        // ---------- search / lists ----------
        private async Task SearchOrPlayAsync()
        {
            string text = searchBox.Text.Trim();
            if (text.Length == 0) return;
            if (Regex.IsMatch(text, @"twitch\.tv/"))
            {
                PlayTwitchFromSearchBox();
                return;
            }
            if (Regex.IsMatch(text, @"youtube\.com/|youtu\.be/"))
            {
                if (IsPlaylistUrl(text)) await ExpandPlaylistAsync(text, "再生リスト");
                else PlayYouTube(text, text);
                return;
            }
            await SearchYouTubeAsync(text);
        }

        private static string CookiesPath => Path.Combine(DataDir, "youtube-cookies.txt");
        private static bool HasCookies => File.Exists(CookiesPath);
        private string CookiesArg =>
            !string.IsNullOrEmpty(config.CookieBrowser)
                ? "--cookies-from-browser " + config.CookieBrowser + " "
                : HasCookies ? "--cookies \"" + CookiesPath + "\" " : "";

        private async Task SearchYouTubeAsync(string query)
        {
            await FetchYouTubeListAsync(
                "\"ytsearch30:" + query.Replace("\"", "") + "\"",
                "YouTube検索: " + query,
                "YouTubeを検索中: " + query);
        }

        private async Task RefreshSubscriptionsAsync()
        {
            if (!HasCookies)
            {
                SetStatus("登録チャンネルの新着にはYouTubeログイン（クッキー取り込み）が必要です。「設定」から取り込んでください。");
                ShowSettings();
                return;
            }
            await FetchYouTubeListAsync(
                "--playlist-end 50 \"https://www.youtube.com/feed/subscriptions\"",
                "登録チャンネルの新着",
                "登録チャンネルの新着を取得中...");
        }

        private async Task FetchYouTubeListAsync(string targetArgs, string listTitleText, string statusText, string mode = "youtube")
        {
            string ytdlp = ResolveTool("yt-dlp");
            if (ytdlp == null) { SetStatus("yt-dlpが見つかりません。winget install yt-dlp.yt-dlp で入れてください。"); return; }
            SetStatus(statusText);
            var results = new List<ListEntry>();
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = ytdlp,
                    Arguments = "--flat-playlist --dump-json --no-warnings --extractor-args \"youtube:lang=ja\" " + CookiesArg + targetArgs,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.UTF8,
                };
                using (var proc = Process.Start(psi))
                {
                    string line;
                    while ((line = await proc.StandardOutput.ReadLineAsync()) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        try
                        {
                            using (var doc = JsonDocument.Parse(line))
                            {
                                var r = doc.RootElement;
                                string id = GetStr(r, "id");
                                if (string.IsNullOrEmpty(id)) continue;
                                string title = GetStr(r, "title");
                                string channel = GetStr(r, "channel");
                                if (string.IsNullOrEmpty(channel)) channel = GetStr(r, "uploader");
                                string sub = channel;
                                if (r.TryGetProperty("duration", out var dur) && dur.ValueKind == JsonValueKind.Number)
                                    sub += "  " + FormatDuration(dur.GetDouble());
                                if (r.TryGetProperty("view_count", out var vc) && vc.ValueKind == JsonValueKind.Number)
                                    sub += "  " + FormatCount(vc.GetDouble()) + "回再生";
                                if (GetStr(r, "live_status") == "is_live") sub = "● ライブ中  " + sub;
                                string entryUrl = GetStr(r, "url");
                                bool isPlaylist = entryUrl.Contains("/playlist?") || GetStr(r, "ie_key") == "YoutubeTab";
                                results.Add(new ListEntry
                                {
                                    Title = title,
                                    Sub = isPlaylist ? "再生リスト  " + sub : sub,
                                    Url = isPlaylist
                                        ? (entryUrl.StartsWith("http") ? entryUrl : "https://www.youtube.com/playlist?list=" + id)
                                        : "https://www.youtube.com/watch?v=" + id,
                                ThumbUrl = isPlaylist ? "" : "https://i.ytimg.com/vi/" + id + "/mqdefault.jpg",
                                });
                            }
                        }
                        catch { }
                    }
                    await Task.Run(() => proc.WaitForExit(5000));
                }
            }
            catch (Exception ex)
            {
                SetStatus("取得に失敗しました: " + ex.Message);
                return;
            }
            SetEntries(mode, listTitleText, results);
            SetStatus(results.Count == 0
                ? "0件でした。クッキーの期限切れの可能性があります（設定から取り込み直し）。"
                : results.Count + "件。ダブルクリックで再生します。");
        }

        private static string GetStr(JsonElement el, string name)
        {
            return el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "";
        }

        private static string FormatDuration(double seconds)
        {
            var ts = TimeSpan.FromSeconds(seconds);
            return ts.TotalHours >= 1
                ? string.Format("{0}:{1:00}:{2:00}", (int)ts.TotalHours, ts.Minutes, ts.Seconds)
                : string.Format("{0}:{1:00}", ts.Minutes, ts.Seconds);
        }

        private static string FormatCount(double n)
        {
            if (n >= 100000000) return (n / 100000000).ToString("0.0") + "億";
            if (n >= 10000) return (n / 10000).ToString("0.0") + "万";
            return n.ToString("0");
        }


        // ---------- YouTube home / related (Innertube, cookie login) ----------
        private string currentVideoId = "";

        private Dictionary<string, string> ReadCookies()
        {
            var cookies = new Dictionary<string, string>();
            if (!HasCookies) return cookies;
            try
            {
                foreach (var rawLine in File.ReadAllLines(CookiesPath))
                {
                    string line = rawLine.Trim();
                    if (line.StartsWith("#HttpOnly_")) line = line.Substring(10);
                    else if (line.StartsWith("#") || line.Length == 0) continue;
                    var parts = line.Split('\t');
                    if (parts.Length < 7) continue;
                    string domain = parts[0];
                    if (!domain.Contains("youtube.com") && !domain.Contains("google.com")) continue;
                    cookies[parts[5]] = parts[6];
                }
            }
            catch { }
            return cookies;
        }

        // YouTubeはクッキーを定期的にローテーションする。更新分を保存しないと
        // 取り込んだクッキーがすぐ無効になるため、Set-Cookieをファイルへ反映する。
        private void SaveRotatedCookies(HttpResponseMessage resp)
        {
            try
            {
                if (!HasCookies || !resp.Headers.TryGetValues("Set-Cookie", out var headers)) return;
                var updates = new Dictionary<string, string>();
                foreach (var header in headers)
                {
                    string pair = header.Split(';')[0];
                    int eq = pair.IndexOf('=');
                    if (eq > 0) updates[pair.Substring(0, eq).Trim()] = pair.Substring(eq + 1).Trim();
                }
                if (updates.Count == 0) return;
                var lines = new List<string>(File.ReadAllLines(CookiesPath));
                for (int i = 0; i < lines.Count; i++)
                {
                    string line = lines[i];
                    string prefix = "";
                    if (line.StartsWith("#HttpOnly_")) { prefix = "#HttpOnly_"; line = line.Substring(10); }
                    var parts = line.Split('\t');
                    if (parts.Length < 7) continue;
                    if (updates.TryGetValue(parts[5], out var newValue))
                    {
                        parts[6] = newValue;
                        lines[i] = prefix + string.Join("\t", parts);
                    }
                }
                File.WriteAllLines(CookiesPath, lines);
            }
            catch { }
        }

        private async Task<List<ListEntry>> InnertubeListAsync(string endpoint, string bodyJson)
        {
            var results = new List<ListEntry>();
            var cookies = ReadCookies();
            using (var req = new HttpRequestMessage(HttpMethod.Post,
                "https://www.youtube.com/youtubei/v1/" + endpoint + "?key=AIzaSyAO_FJ2SlqU8Q4STEHLGCilw_Y9_11qcW8&prettyPrint=false"))
            {
                req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
                req.Headers.TryAddWithoutValidation("User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                req.Headers.TryAddWithoutValidation("X-YouTube-Client-Name", "1");
                req.Headers.TryAddWithoutValidation("X-YouTube-Client-Version", "2.20241201.00.00");
                req.Headers.TryAddWithoutValidation("Origin", "https://www.youtube.com");
                req.Headers.TryAddWithoutValidation("Accept-Language", "ja-JP,ja;q=0.9");
                if (cookies.Count > 0)
                {
                    var sb = new StringBuilder();
                    foreach (var kv in cookies)
                    {
                        if (sb.Length > 0) sb.Append("; ");
                        sb.Append(kv.Key).Append('=').Append(kv.Value);
                    }
                    req.Headers.TryAddWithoutValidation("Cookie", sb.ToString());
                    string sapisid = null;
                    if (cookies.TryGetValue("SAPISID", out var s1)) sapisid = s1;
                    else if (cookies.TryGetValue("__Secure-3PAPISID", out var s2)) sapisid = s2;
                    if (!string.IsNullOrEmpty(sapisid))
                    {
                        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        using (var sha = SHA1.Create())
                        {
                            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(ts + " " + sapisid + " https://www.youtube.com"));
                            req.Headers.TryAddWithoutValidation("Authorization",
                                "SAPISIDHASH " + ts + "_" + Convert.ToHexString(hash).ToLowerInvariant());
                        }
                    }
                }
                var resp = await Http.SendAsync(req);
                SaveRotatedCookies(resp);
                resp.EnsureSuccessStatusCode();
                string json = await resp.Content.ReadAsStringAsync();
                using (var doc = JsonDocument.Parse(json))
                {
                    var seen = new HashSet<string>();
                    ExtractVideos(doc.RootElement, results, seen);
                }
            }
            return results;
        }

        private static string RunsText(JsonElement el)
        {
            if (el.ValueKind != JsonValueKind.Object) return "";
            if (el.TryGetProperty("simpleText", out var st) && st.ValueKind == JsonValueKind.String)
                return st.GetString();
            if (el.TryGetProperty("runs", out var runs) && runs.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var run in runs.EnumerateArray())
                    if (run.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String)
                        sb.Append(tx.GetString());
                return sb.ToString();
            }
            return "";
        }

        private void ExtractVideos(JsonElement el, List<ListEntry> results, HashSet<string> seen)
        {
            if (results.Count >= 50) return;
            if (el.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in el.EnumerateObject())
                {
                    if (prop.Name == "lockupViewModel" && prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        // 関連動画などの新形式
                        var v = prop.Value;
                        string id = GetStr(v, "contentId");
                        string type = GetStr(v, "contentType");
                        if (!string.IsNullOrEmpty(id) && (type.Contains("VIDEO") || type.Contains("PLAYLIST")) && seen.Add(id) && id != currentVideoId
                            && v.TryGetProperty("metadata", out var mdWrap)
                            && mdWrap.TryGetProperty("lockupMetadataViewModel", out var md))
                        {
                            string title = "";
                            if (md.TryGetProperty("title", out var titleEl))
                                title = GetStr(titleEl, "content");
                            var subParts = new List<string>();
                            if (md.TryGetProperty("metadata", out var inner)
                                && inner.TryGetProperty("contentMetadataViewModel", out var cmv)
                                && cmv.TryGetProperty("metadataRows", out var rows)
                                && rows.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var row in rows.EnumerateArray())
                                {
                                    if (!row.TryGetProperty("metadataParts", out var parts)
                                        || parts.ValueKind != JsonValueKind.Array) continue;
                                    foreach (var part in parts.EnumerateArray())
                                    {
                                        if (part.TryGetProperty("text", out var textEl))
                                        {
                                            string c = GetStr(textEl, "content");
                                            if (!string.IsNullOrEmpty(c)) subParts.Add(c);
                                        }
                                    }
                                }
                            }
                            string duration = FindBadgeText(v);
                            string sub = string.Join("  ", subParts);
                            if (!string.IsNullOrEmpty(duration)) sub += "  " + duration;
                            if (duration.Contains("ライブ") || duration.Contains("LIVE"))
                                sub = "● ライブ中  " + sub;
                            bool isPlaylist = type.Contains("PLAYLIST");
                            results.Add(new ListEntry
                            {
                                Title = title,
                                Sub = isPlaylist ? "再生リスト  " + sub : sub,
                                Url = isPlaylist
                                    ? "https://www.youtube.com/playlist?list=" + id
                                    : "https://www.youtube.com/watch?v=" + id,
                                ThumbUrl = isPlaylist ? "" : "https://i.ytimg.com/vi/" + id + "/mqdefault.jpg",
                            });
                        }
                        continue;
                    }
                    if ((prop.Name == "videoRenderer" || prop.Name == "compactVideoRenderer" || prop.Name == "gridVideoRenderer")
                        && prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        var v = prop.Value;
                        string id = GetStr(v, "videoId");
                        if (!string.IsNullOrEmpty(id) && seen.Add(id) && id != currentVideoId)
                        {
                            string title = v.TryGetProperty("title", out var t) ? RunsText(t) : "";
                            string owner = "";
                            if (v.TryGetProperty("ownerText", out var o)) owner = RunsText(o);
                            else if (v.TryGetProperty("shortBylineText", out var o2)) owner = RunsText(o2);
                            else if (v.TryGetProperty("longBylineText", out var o3)) owner = RunsText(o3);
                            string length = v.TryGetProperty("lengthText", out var l) ? RunsText(l) : "";
                            string views = "";
                            if (v.TryGetProperty("viewCountText", out var vc)) views = RunsText(vc);
                            else if (v.TryGetProperty("shortViewCountText", out var vc2)) views = RunsText(vc2);
                            bool live = false;
                            if (v.TryGetProperty("badges", out var badges) && badges.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var badge in badges.EnumerateArray())
                                {
                                    if (badge.TryGetProperty("metadataBadgeRenderer", out var mbr)
                                        && GetStr(mbr, "style").Contains("LIVE"))
                                        live = true;
                                }
                            }
                            string sub = owner;
                            if (!string.IsNullOrEmpty(length)) sub += "  " + length;
                            if (!string.IsNullOrEmpty(views)) sub += "  " + views;
                            if (live) sub = "● ライブ中  " + sub;
                            results.Add(new ListEntry
                            {
                                Title = title,
                                Sub = sub,
                                Url = "https://www.youtube.com/watch?v=" + id,
                                    ThumbUrl = "https://i.ytimg.com/vi/" + id + "/mqdefault.jpg",
                            });
                        }
                        continue;
                    }
                    ExtractVideos(prop.Value, results, seen);
                }
            }
            else if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in el.EnumerateArray())
                    ExtractVideos(item, results, seen);
            }
        }

        private static string FindBadgeText(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in el.EnumerateObject())
                {
                    if (prop.Name == "thumbnailBadgeViewModel" && prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        string text = GetStr(prop.Value, "text");
                        if (!string.IsNullOrEmpty(text)) return text;
                    }
                    string found = FindBadgeText(prop.Value);
                    if (!string.IsNullOrEmpty(found)) return found;
                }
            }
            else if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in el.EnumerateArray())
                {
                    string found = FindBadgeText(item);
                    if (!string.IsNullOrEmpty(found)) return found;
                }
            }
            return "";
        }

        private static string InnertubeContext()
        {
            return "\"context\":{\"client\":{\"clientName\":\"WEB\",\"clientVersion\":\"2.20241201.00.00\","
                + "\"hl\":\"ja\",\"gl\":\"JP\"}}";
        }

        private async Task RefreshHomeAsync()
        {
            SetStatus(HasCookies ? "ホームのおすすめを取得中..." : "ホームを取得中（未ログインのおすすめです）...");
            try
            {
                var results = await InnertubeListAsync("browse",
                    "{" + InnertubeContext() + ",\"browseId\":\"FEwhat_to_watch\"}");
                if (results.Count == 0)
                {
                    // Innertubeで取れない場合はyt-dlp経由でホームを取る
                    await FetchYouTubeListAsync(
                        "--playlist-end 50 \"https://www.youtube.com/\"",
                        HasCookies ? "ホームのおすすめ" : "ホーム（未ログイン）",
                        "ホームを取得中...");
                    return;
                }
                SetEntries("youtube", HasCookies ? "ホームのおすすめ" : "ホーム（未ログイン）", results);
                SetStatus(results.Count == 0
                    ? "取得できませんでした。クッキーの期限切れの可能性があります（設定から取り込み直し）。"
                    : results.Count + "件。ダブルクリックで再生、再生中に「関連動画」で回遊できます。");
            }
            catch (Exception ex)
            {
                SetStatus("ホームの取得に失敗しました: " + ex.Message);
            }
        }

        private async Task RefreshRelatedAsync()
        {
            if (string.IsNullOrEmpty(currentVideoId))
            {
                SetStatus("関連動画はYouTube動画の再生中に使えます。");
                return;
            }
            SetStatus("関連動画を取得中...");
            try
            {
                var results = await InnertubeListAsync("next",
                    "{" + InnertubeContext() + ",\"videoId\":\"" + currentVideoId + "\"}");
                SetEntries("youtube", "関連動画", results);
                SetStatus(results.Count == 0
                    ? "関連動画を取得できませんでした。"
                    : results.Count + "件。ダブルクリックで再生して、そのまま回遊できます。");
            }
            catch (Exception ex)
            {
                SetStatus("関連動画の取得に失敗しました: " + ex.Message);
            }
        }


        private async Task SearchTwitchAsync()
        {
            string query = searchBox.Text.Trim();
            if (query.Length == 0)
            {
                SetStatus("検索欄にチャンネル名やキーワードを入れて「Twitch検索」を押してください。");
                return;
            }
            if (string.IsNullOrEmpty(config.Token) || string.IsNullOrEmpty(config.ClientId))
            {
                SetStatus("Twitch検索にはTwitch設定（トークン登録）が必要です。");
                ShowSettings();
                return;
            }
            SetStatus("Twitchを検索中: " + query);
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get,
                    "https://api.twitch.tv/helix/search/channels?query=" + Uri.EscapeDataString(query) + "&first=50"))
                {
                    req.Headers.Add("Authorization", "Bearer " + config.Token);
                    req.Headers.Add("Client-Id", config.ClientId);
                    var resp = await Http.SendAsync(req);
                    resp.EnsureSuccessStatusCode();
                    using (var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()))
                    {
                        var live = new List<ListEntry>();
                        var offline = new List<ListEntry>();
                        foreach (var c in doc.RootElement.GetProperty("data").EnumerateArray())
                        {
                            string login = GetStr(c, "broadcaster_login");
                            string name = GetStr(c, "display_name");
                            string game = GetStr(c, "game_name");
                            string title = GetStr(c, "title");
                            bool isLive = c.TryGetProperty("is_live", out var lv) && lv.ValueKind == JsonValueKind.True;
                            var entry = new ListEntry
                            {
                                Title = (isLive ? "● " : "") + name + (string.IsNullOrEmpty(title) ? "" : "  " + title),
                                Sub = (isLive ? "配信中" : "オフライン") + (string.IsNullOrEmpty(game) ? "" : "  " + game) + "  @" + login,
                                Url = "https://www.twitch.tv/" + login,
                                Channel = login,
                                ThumbUrl = GetStr(c, "thumbnail_url"),
                            };
                            (isLive ? live : offline).Add(entry);
                        }
                        live.AddRange(offline);
                        SetEntries("twitch", "Twitch検索: " + query, live);
                        SetStatus(live.Count + "件（配信中を上に表示）。ダブルクリックで再生＋チャット表示。");
                    }
                }
            }
            catch
            {
                SetStatus("Twitch検索に失敗しました。トークンの期限切れの可能性があります（設定から再登録）。");
            }
        }

        private async Task RefreshLiveListAsync()
        {
            OpenChatUi();
            if (string.IsNullOrEmpty(config.Token) || string.IsNullOrEmpty(config.ClientId))
            {
                SetEntries("live", "フォロー中の配信中", new List<ListEntry>());
                SetStatus("フォロー中一覧にはTwitch設定（トークン登録）が必要です。右上の「Twitch設定」から登録してください。");
                return;
            }
            SetStatus("フォロー中の配信中を取得中...");
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, "https://api.twitch.tv/helix/users"))
                {
                    req.Headers.Add("Authorization", "Bearer " + config.Token);
                    req.Headers.Add("Client-Id", config.ClientId);
                    var resp = await Http.SendAsync(req);
                    resp.EnsureSuccessStatusCode();
                    using (var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()))
                    {
                        string userId = doc.RootElement.GetProperty("data")[0].GetProperty("id").GetString();
                        using (var req2 = new HttpRequestMessage(HttpMethod.Get,
                            "https://api.twitch.tv/helix/streams/followed?user_id=" + userId + "&first=100"))
                        {
                            req2.Headers.Add("Authorization", "Bearer " + config.Token);
                            req2.Headers.Add("Client-Id", config.ClientId);
                            var resp2 = await Http.SendAsync(req2);
                            resp2.EnsureSuccessStatusCode();
                            using (var doc2 = JsonDocument.Parse(await resp2.Content.ReadAsStringAsync()))
                            {
                                var results = new List<ListEntry>();
                                foreach (var s in doc2.RootElement.GetProperty("data").EnumerateArray())
                                {
                                    string login = GetStr(s, "user_login");
                                    string name = GetStr(s, "user_name");
                                    int viewers = s.TryGetProperty("viewer_count", out var v) ? v.GetInt32() : 0;
                                    results.Add(new ListEntry
                                    {
                                        Title = "● " + name + "  " + GetStr(s, "title"),
                                        Sub = "視聴者 " + viewers + "人  " + GetStr(s, "game_name"),
                                        Url = "https://www.twitch.tv/" + login,
                                        Channel = login,
                                        ThumbUrl = GetStr(s, "thumbnail_url").Replace("{width}", "320").Replace("{height}", "180"),
                                    });
                                }
                                SetEntries("live", "フォロー中の配信中（" + results.Count + "件）", results);
                                SetStatus("フォロー中の配信中 " + results.Count + "件。ダブルクリックで再生＋チャット表示。");
                            }
                        }
                    }
                }
            }
            catch
            {
                SetStatus("一覧の取得に失敗しました。トークンの期限切れの可能性があります（Twitch設定から再登録）。");
            }
        }

        // ---------- favorites ----------
        private static string AppDir => AppDomain.CurrentDomain.BaseDirectory;
        private static string DataDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StreamLite");
        private static string FavoritesPath => Path.Combine(DataDir, "favorites.json");

        private List<string> LoadFavorites()
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var path in new[]
            {
                FavoritesPath,
                Path.Combine(AppDir, "favorites.json"),
                Path.Combine(profile, "Downloads", "streamlite-app", "streamlite-app", "favorites.json"),
                Path.Combine(profile, "Downloads", "streamlite-app", "favorites.json"),
                Path.Combine(profile, "Downloads", "stream-lite", "stream-lite", "favorites.json"),
            })
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path));
                    if (list != null) return list;
                }
                catch { }
            }
            return new List<string>();
        }

        private void SaveFavorites(List<string> favorites)
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                File.WriteAllText(FavoritesPath, JsonSerializer.Serialize(favorites));
            }
            catch { }
        }

        private void LoadFavoritesIntoList()
        {
            var results = new List<ListEntry>();
            foreach (var url in LoadFavorites())
            {
                var m = Regex.Match(url, @"twitch\.tv/([A-Za-z0-9_]+)");
                results.Add(new ListEntry
                {
                    Title = url,
                    Sub = m.Success ? "Twitch" : "YouTube",
                    Url = url,
                    Channel = m.Success ? m.Groups[1].Value.ToLower() : "",
                });
            }
            SetEntries("favorites", "お気に入り", results);
        }

        private void AddFavorite()
        {
            string url = currentUrl;
            int i = listBox.SelectedIndex;
            if (i >= 0 && i < entries.Count) url = entries[i].Url;
            if (string.IsNullOrEmpty(url)) { SetStatus("追加する動画・配信がありません。"); return; }
            var favorites = LoadFavorites();
            if (!favorites.Contains(url))
            {
                favorites.Add(url);
                SaveFavorites(favorites);
            }
            SetStatus("お気に入りに追加しました: " + url);
            if (listMode == "favorites") LoadFavoritesIntoList();
        }

        private void RemoveFavorite()
        {
            if (listMode != "favorites") { SetStatus("お気に入り一覧で選択してから削除してください。"); return; }
            int i = listBox.SelectedIndex;
            if (i < 0 || i >= entries.Count) return;
            var favorites = LoadFavorites();
            favorites.Remove(entries[i].Url);
            SaveFavorites(favorites);
            LoadFavoritesIntoList();
        }

        // ---------- chat ----------
        private void DisconnectChat()
        {
            try { chatCts?.Cancel(); } catch { }
            try { chatClient?.Close(); } catch { }
            chatClient = null;
            chatWriter = null;
            chatAuthed = false;
        }

        private void CloseChatUi()
        {
            DisconnectChat();
            // YouTube視聴中はTwitchチャット欄自体を閉じて映像を広げる
            try { innerSplit.Panel2Collapsed = true; } catch { }
            chatChannel = "";
            chatTitle.Text = "Twitchチャット";
            chatBox.Clear();
            chatInput.Text = "";
            chatInput.Enabled = false;
            chatInput.PlaceholderText = "Twitch配信の再生中のみ投稿できます";
        }

        private void OpenChatUi()
        {
            try
            {
                if (!wideMode && innerSplit.Panel2Collapsed)
                {
                    innerSplit.Panel2Collapsed = false;
                    int inner = innerSplit.Width;
                    if (inner > 700) innerSplit.SplitterDistance = inner - 320;
                }
            }
            catch { }
        }

        private void ConnectChat(string channel)
        {
            DisconnectChat();
            OpenChatUi();
            chatChannel = channel;
            chatBox.Clear();
            chatInput.Enabled = true;
            chatInput.PlaceholderText = "チャットに投稿（Enter）";
            chatTitle.Text = "Twitchチャット: #" + channel;
            chatCts = new CancellationTokenSource();
            var token = chatCts.Token;
            Task.Run(() => ChatLoop(channel, token), token);
        }

        private async Task ChatLoop(string channel, CancellationToken token)
        {
            try
            {
                chatClient = new TcpClient();
                await chatClient.ConnectAsync("irc.chat.twitch.tv", 6697);
                var ssl = new SslStream(chatClient.GetStream(), false);
                await ssl.AuthenticateAsClientAsync("irc.chat.twitch.tv");
                var reader = new StreamReader(ssl, Encoding.UTF8);
                lock (chatLock)
                {
                    chatWriter = new StreamWriter(ssl, Encoding.UTF8) { AutoFlush = true };
                }
                WriteChatLine("CAP REQ :twitch.tv/tags twitch.tv/commands");
                if (!string.IsNullOrEmpty(config.Token) && !string.IsNullOrEmpty(config.Username))
                {
                    WriteChatLine("PASS oauth:" + config.Token);
                    WriteChatLine("NICK " + config.Username);
                    chatAuthed = true;
                    AppendSystem("接続中: #" + channel + "（投稿可: " + config.Username + "）");
                }
                else
                {
                    WriteChatLine("PASS SCHMOOPIIE");
                    WriteChatLine("NICK justinfan" + new Random().Next(10000, 99999));
                    chatAuthed = false;
                    AppendSystem("接続中: #" + channel + "（読み取り専用。投稿はTwitch設定から）");
                }
                WriteChatLine("JOIN #" + channel);

                string line;
                while (!token.IsCancellationRequested && (line = await reader.ReadLineAsync()) != null)
                {
                    if (line.StartsWith("PING"))
                    {
                        WriteChatLine("PONG :tmi.twitch.tv");
                        continue;
                    }
                    ParseChatLine(line);
                }
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                    AppendSystem("チャット接続エラー: " + ex.Message);
            }
        }

        private void WriteChatLine(string line)
        {
            lock (chatLock)
            {
                chatWriter?.WriteLine(line);
            }
        }

        private void ParseChatLine(string line)
        {
            var privmsg = Regex.Match(line, @"PRIVMSG #[^ ]+ :(.*)$");
            if (privmsg.Success)
            {
                string message = privmsg.Groups[1].Value;
                string name = "unknown";
                var nameMatch = Regex.Match(line, @"display-name=([^;]*);");
                if (nameMatch.Success && nameMatch.Groups[1].Value.Length > 0)
                    name = nameMatch.Groups[1].Value.Replace("\\s", " ");
                else
                {
                    var userMatch = Regex.Match(line, @":([^!]+)!");
                    if (userMatch.Success) name = userMatch.Groups[1].Value;
                }
                Color color = Color.FromArgb(140, 200, 255);
                var colorMatch = Regex.Match(line, @"[@;]color=(#[0-9A-Fa-f]{6});");
                if (colorMatch.Success)
                {
                    try { color = ColorTranslator.FromHtml(colorMatch.Groups[1].Value); } catch { }
                }
                AppendChat(name, color, message);
                return;
            }
            var notice = Regex.Match(line, @"NOTICE [^ ]+ :(.*)$");
            if (notice.Success) AppendSystem(notice.Groups[1].Value);
        }

        private void AppendSystem(string message)
        {
            AppendChat("system", Color.Gray, message);
        }

        private void AppendChat(string name, Color nameColor, string message)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke(new Action(() => AppendChat(name, nameColor, message))); return; }
            if (chatBox.Lines.Length > 600)
            {
                chatBox.Select(0, chatBox.GetFirstCharIndexFromLine(200));
                chatBox.SelectedText = "";
            }
            chatBox.SelectionStart = chatBox.TextLength;
            chatBox.SelectionLength = 0;
            chatBox.SelectionColor = Color.Gray;
            chatBox.AppendText("[" + DateTime.Now.ToString("HH:mm") + "] ");
            chatBox.SelectionColor = nameColor;
            chatBox.AppendText(name + ": ");
            chatBox.SelectionColor = Fg;
            chatBox.AppendText(message + "\r\n");
            chatBox.SelectionStart = chatBox.TextLength;
            chatBox.ScrollToCaret();
        }

        private void SendChat()
        {
            string text = chatInput.Text.Trim();
            if (text.Length == 0) return;
            if (string.IsNullOrEmpty(config.Token) || string.IsNullOrEmpty(config.Username))
            {
                SetStatus("投稿にはTwitch設定（トークン登録）が必要です。");
                ShowSettings();
                return;
            }
            if (chatWriter == null || !chatAuthed || string.IsNullOrEmpty(chatChannel))
            {
                SetStatus("チャットにログイン接続できていません。Twitch配信を再生してから投稿してください。");
                return;
            }
            try
            {
                WriteChatLine("PRIVMSG #" + chatChannel + " :" + text);
                AppendChat(config.Username, Color.Gold, text);
                chatInput.Text = "";
            }
            catch (Exception ex)
            {
                SetStatus("投稿に失敗しました: " + ex.Message);
            }
        }

        // ---------- config / settings ----------
        private static string ConfigPath => Path.Combine(DataDir, "twitch-config.json");

        private static string Protect(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(text), null, DataProtectionScope.CurrentUser);
            return Convert.ToHexString(bytes);
        }

        private static string Unprotect(string hex)
        {
            if (string.IsNullOrEmpty(hex)) return "";
            try
            {
                var bytes = ProtectedData.Unprotect(Convert.FromHexString(hex), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(bytes);
            }
            catch { return ""; }
        }

        private void LoadConfig()
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var path in new[]
            {
                ConfigPath,
                Path.Combine(AppDir, "twitch-config.json"),
                Path.Combine(profile, "Downloads", "streamlite-app", "streamlite-app", "twitch-config.json"),
                Path.Combine(profile, "Downloads", "streamlite-app", "twitch-config.json"),
                Path.Combine(profile, "Downloads", "stream-lite", "stream-lite", "twitch-config.json"),
                Path.Combine(profile, "Downloads", "stream-lite", "twitch-config.json"),
            })
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
                    {
                        var r = doc.RootElement;
                        config.Username = GetStr(r, "username");
                        config.Token = Unprotect(GetStr(r, "token"));
                        config.ClientId = Unprotect(GetStr(r, "clientId"));
                    }
                    if (!string.IsNullOrEmpty(config.Token))
                    {
                        if (path != ConfigPath) SaveConfig();
                        return;
                    }
                }
                catch { }
            }
        }

        private void SaveConfig()
        {
            try
            {
                var json = JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["username"] = config.Username,
                    ["token"] = Protect(config.Token),
                    ["clientId"] = Protect(config.ClientId),
                });
                Directory.CreateDirectory(DataDir);
                File.WriteAllText(ConfigPath, json);
            }
            catch (Exception ex)
            {
                SetStatus("設定の保存に失敗しました: " + ex.Message);
            }
        }


        // ---------- YouTube login inside the app (WebView2) ----------
        // ログイン専用の小さなブラウザをアプリ内に持ち、クッキーを自動で
        // 取り直し続けることで、書き出し・取り込み直しを不要にする。
        private static string WebView2Dir => Path.Combine(DataDir, "WebView2");
        private static string CookieStampPath => Path.Combine(DataDir, "cookie-refresh.txt");
        private bool cookieRefreshing;

        private async Task<CoreWebView2Environment> CreateWebView2EnvironmentAsync()
        {
            Directory.CreateDirectory(WebView2Dir);
            return await CoreWebView2Environment.CreateAsync(null, WebView2Dir);
        }

        private async Task<bool> HarvestCookiesAsync(CoreWebView2 core)
        {
            var seen = new HashSet<string>();
            var lines = new List<string>
            {
                "# Netscape HTTP Cookie File",
                "# Generated by StreamLite (in-app YouTube login)",
            };
            bool hasLogin = false;
            foreach (var uri in new[] { "https://www.youtube.com/", "https://accounts.google.com/", "https://www.google.com/" })
            {
                List<CoreWebView2Cookie> cookies;
                try { cookies = await core.CookieManager.GetCookiesAsync(uri); }
                catch { continue; }
                foreach (var c in cookies)
                {
                    string key = c.Domain + "\t" + c.Path + "\t" + c.Name;
                    if (!seen.Add(key)) continue;
                    if (c.Name == "SAPISID" || c.Name == "__Secure-3PAPISID" || c.Name == "LOGIN_INFO") hasLogin = true;
                    long expires = c.IsSession
                        ? DateTimeOffset.UtcNow.AddYears(1).ToUnixTimeSeconds()
                        : new DateTimeOffset(c.Expires.ToUniversalTime()).ToUnixTimeSeconds();
                    lines.Add(string.Join("\t", new[]
                    {
                        c.Domain,
                        c.Domain.StartsWith(".") ? "TRUE" : "FALSE",
                        string.IsNullOrEmpty(c.Path) ? "/" : c.Path,
                        c.IsSecure ? "TRUE" : "FALSE",
                        expires.ToString(),
                        c.Name,
                        c.Value,
                    }));
                }
            }
            if (!hasLogin) return false;
            // ホームが英語化しないよう、言語設定クッキー(PREF)を日本語に固定する
            bool prefFound = false;
            for (int i = 0; i < lines.Count; i++)
            {
                var parts = lines[i].Split('\t');
                if (parts.Length == 7 && parts[5] == "PREF" && parts[0].Contains("youtube"))
                {
                    var vals = new List<string>();
                    foreach (var v in parts[6].Split('&'))
                        if (!v.StartsWith("hl=") && !v.StartsWith("gl=") && v.Length > 0) vals.Add(v);
                    vals.Add("hl=ja"); vals.Add("gl=JP");
                    parts[6] = string.Join("&", vals);
                    lines[i] = string.Join("\t", parts);
                    prefFound = true;
                }
            }
            if (!prefFound)
                lines.Add(".youtube.com\tTRUE\t/\tTRUE\t"
                    + DateTimeOffset.UtcNow.AddYears(1).ToUnixTimeSeconds()
                    + "\tPREF\thl=ja&gl=JP");
            Directory.CreateDirectory(DataDir);
            File.WriteAllLines(CookiesPath, lines);
            File.WriteAllText(CookieStampPath, DateTime.UtcNow.ToString("o"));
            return true;
        }

        private async Task<bool> ShowYouTubeLoginAsync(Form owner)
        {
            using (var form = new Form())
            {
                form.Text = "YouTubeにログイン（StreamLite内ブラウザ）";
                form.Size = new Size(920, 780);
                form.Font = new Font("Yu Gothic UI", 10f);
                form.BackColor = Bg;
                form.ForeColor = Fg;
                form.StartPosition = FormStartPosition.CenterParent;

                var bottom = new Panel { Dock = DockStyle.Bottom, Height = 56, BackColor = PanelBg };
                var saveButton = MakeButton("ログイン完了 → クッキーを保存して閉じる", 380);
                saveButton.Location = new Point(12, 10);
                var note = new Label
                {
                    Text = "ログインが終わったら左のボタンを押してください。以後は自動で更新されます。",
                    Location = new Point(404, 18),
                    Size = new Size(500, 24),
                };
                bottom.Controls.Add(saveButton);
                bottom.Controls.Add(note);

                var web = new WebView2 { Dock = DockStyle.Fill };
                form.Controls.Add(web);
                form.Controls.Add(bottom);

                bool saved = false;
                saveButton.Click += async (s, e) =>
                {
                    saveButton.Enabled = false;
                    try
                    {
                        if (web.CoreWebView2 != null && await HarvestCookiesAsync(web.CoreWebView2))
                        {
                            saved = true;
                            form.DialogResult = DialogResult.OK;
                            form.Close();
                            return;
                        }
                        MessageBox.Show(form, "ログインが確認できませんでした。YouTubeにログインした状態で、もう一度押してください。");
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(form, "クッキーの保存に失敗しました: " + ex.Message);
                    }
                    saveButton.Enabled = true;
                };

                form.Shown += async (s, e) =>
                {
                    try
                    {
                        var env = await CreateWebView2EnvironmentAsync();
                        await web.EnsureCoreWebView2Async(env);
                        web.CoreWebView2.Settings.UserAgent =
                            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0";
                        web.CoreWebView2.Navigate(
                            "https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fwww.youtube.com%2F");
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(form, "ログイン用ブラウザを開けませんでした（WebView2ランタイムが必要です）: " + ex.Message);
                        form.Close();
                    }
                };

                form.ShowDialog(owner);
                return saved;
            }
        }

        // アプリ内ログイン済みなら、裏でYouTubeを開いてクッキーを取り直す。
        // セッションが生き続けるので、期限切れの取り込み直しが不要になる。
        private async Task RefreshCookiesInBackgroundAsync(bool force)
        {
            if (cookieRefreshing || !Directory.Exists(WebView2Dir)) return;
            if (!force && File.Exists(CookieStampPath))
            {
                try
                {
                    var stamp = DateTime.Parse(File.ReadAllText(CookieStampPath)).ToUniversalTime();
                    if (DateTime.UtcNow - stamp < TimeSpan.FromHours(6)) return;
                }
                catch { }
            }
            cookieRefreshing = true;
            Form form = null;
            try
            {
                form = new Form
                {
                    Size = new Size(800, 600),
                    Location = new Point(-3000, -3000),
                    ShowInTaskbar = false,
                    FormBorderStyle = FormBorderStyle.None,
                };
                var web = new WebView2 { Dock = DockStyle.Fill };
                form.Controls.Add(web);
                form.Show();
                var env = await CreateWebView2EnvironmentAsync();
                await web.EnsureCoreWebView2Async(env);
                var done = new TaskCompletionSource<bool>();
                web.CoreWebView2.NavigationCompleted += (s, e) => done.TrySetResult(e.IsSuccess);
                web.CoreWebView2.Navigate("https://www.youtube.com/");
                await Task.WhenAny(done.Task, Task.Delay(20000));
                await Task.Delay(2000);
                if (await HarvestCookiesAsync(web.CoreWebView2))
                    SetStatus("YouTubeログインを自動更新しました。");
            }
            catch { }
            finally
            {
                try { form?.Close(); form?.Dispose(); } catch { }
                cookieRefreshing = false;
            }
        }

        private void ShowSettings()
        {
            using (var dialog = new Form())
            {
                dialog.Text = "設定（Twitch / YouTube）";
                dialog.Size = new Size(540, 850);
                dialog.Font = new Font("Yu Gothic UI", 10f);
                dialog.BackColor = Bg;
                dialog.ForeColor = Fg;
                dialog.StartPosition = FormStartPosition.CenterParent;
                dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                dialog.MaximizeBox = false;
                dialog.MinimizeBox = false;

                var guide = new Label
                {
                    Text = "チャット投稿とフォロー中一覧にはTwitchのアクセストークンが必要です。\r\n" +
                           "下のボタンで取得ページを開き、chat:read / chat:edit / user:read:follows\r\n" +
                           "の3つにチェックして発行し、ACCESS TOKENとCLIENT IDを貼ってください。\r\n" +
                           "トークンはこのPCのユーザーだけが読める形で暗号化保存されます。",
                    Location = new Point(16, 12),
                    Size = new Size(500, 84),
                };
                dialog.Controls.Add(guide);

                var openButton = MakeButton("トークン取得ページを開く", 230);
                openButton.Location = new Point(16, 100);
                openButton.Click += (s, e) =>
                {
                    try { Process.Start(new ProcessStartInfo("https://twitchtokengenerator.com/") { UseShellExecute = true }); }
                    catch { }
                };
                dialog.Controls.Add(openButton);

                TextBox AddField(string label, int y, string value, bool password)
                {
                    var l = new Label { Text = label, Location = new Point(16, y), Size = new Size(300, 22) };
                    dialog.Controls.Add(l);
                    var box = new TextBox
                    {
                        Location = new Point(16, y + 24),
                        Size = new Size(490, 28),
                        Text = value,
                        BackColor = PanelBg,
                        ForeColor = Fg,
                        BorderStyle = BorderStyle.FixedSingle,
                        UseSystemPasswordChar = password,
                    };
                    dialog.Controls.Add(box);
                    return box;
                }

                var userBox = AddField("Twitchユーザー名", 150, config.Username, false);
                var tokenBox = AddField("ACCESS TOKEN", 214, config.Token, true);
                var clientBox = AddField("CLIENT ID", 278, config.ClientId, false);

                var ytLabel = new Label
                {
                    Text = "YouTubeログイン: " + (HasCookies ? "ログイン済み" : "未ログイン") +
                           "\r\nおすすめは「アプリ内でログイン」。一度ログインすれば、クッキーは" +
                           "\r\n自動で更新され続けるので、期限切れの取り込み直しが不要です。" +
                           "\r\n登録チャンネルの新着やメンバー限定・年齢制限動画の再生に使われます。",
                    Location = new Point(16, 352),
                    Size = new Size(500, 92),
                };
                dialog.Controls.Add(ytLabel);

                var loginButton = MakeButton("アプリ内でYouTubeにログイン（推奨）", 340);
                loginButton.Location = new Point(16, 452);
                loginButton.Click += async (s, e) =>
                {
                    if (await ShowYouTubeLoginAsync(dialog))
                    {
                        config.CookieBrowser = "";
                        SaveConfig();
                        ytLabel.Text = "YouTubeログイン: ログイン済み（自動更新されます）";
                        SetStatus("YouTubeにログインしました。「登録チャンネル」から新着を見られます。");
                    }
                };
                dialog.Controls.Add(loginButton);

                var importButton = MakeButton("クッキーファイルを取り込む", 260);
                importButton.Location = new Point(16, 496);
                importButton.Click += (s, e) =>
                {
                    using (var picker = new OpenFileDialog { Filter = "クッキーファイル (*.txt)|*.txt|すべてのファイル (*.*)|*.*" })
                    {
                        if (picker.ShowDialog(dialog) != DialogResult.OK) return;
                        try
                        {
                            string content = File.ReadAllText(picker.FileName);
                            if (!content.Contains("youtube.com") && !content.Contains(".google.com"))
                            {
                                MessageBox.Show(dialog, "YouTubeのクッキーが含まれていないようです。youtube.com で書き出したファイルを選んでください。");
                                return;
                            }
                            Directory.CreateDirectory(DataDir);
                            File.WriteAllText(CookiesPath, content);
                            ytLabel.Text = "YouTubeログイン: ログイン済み（クッキーファイル方式）";
                            SetStatus("YouTubeクッキーを取り込みました。「登録チャンネル」から新着を見られます。");
                        }
                        catch (Exception ex)
                        {
                            MessageBox.Show(dialog, "取り込みに失敗しました: " + ex.Message);
                        }
                    }
                };
                dialog.Controls.Add(importButton);

                var deleteCookiesButton = MakeButton("クッキーを削除", 150);
                deleteCookiesButton.Location = new Point(366, 452);
                deleteCookiesButton.Click += (s, e) =>
                {
                    try { if (File.Exists(CookiesPath)) File.Delete(CookiesPath); } catch { }
                    try { if (File.Exists(CookieStampPath)) File.Delete(CookieStampPath); } catch { }
                    try { if (Directory.Exists(WebView2Dir)) Directory.Delete(WebView2Dir, true); } catch { }
                    ytLabel.Text = "YouTubeログイン: 未ログイン";
                    SetStatus("YouTubeクッキーを削除しました。");
                };
                dialog.Controls.Add(deleteCookiesButton);

                var browserLabel = new Label
                {
                    Text = "または、ブラウザのログインを直接使う（Firefox推奨。Chrome/Edgeは" +
                           "\r\n暗号化の都合で読めないことがあります。そのブラウザでYouTubeに" +
                           "\r\nログインしておけば、クッキーの取り込み直しが不要になります）:",
                    Location = new Point(16, 545),
                    Size = new Size(500, 66),
                };
                dialog.Controls.Add(browserLabel);

                var browserBox = new ComboBox
                {
                    Location = new Point(16, 615),
                    Size = new Size(260, 28),
                    DropDownStyle = ComboBoxStyle.DropDownList,
                    BackColor = PanelBg,
                    ForeColor = Fg,
                };
                browserBox.Items.AddRange(new object[]
                {
                    "使わない（クッキーファイル方式）", "Firefoxから読む", "Chromeから読む", "Edgeから読む",
                });
                browserBox.SelectedIndex = config.CookieBrowser switch
                {
                    "firefox" => 1,
                    "chrome" => 2,
                    "edge" => 3,
                    _ => 0,
                };
                dialog.Controls.Add(browserBox);

                var startupLabel = new Label { Text = "起動時に表示する一覧", Location = new Point(16, 655), Size = new Size(300, 22) };
                dialog.Controls.Add(startupLabel);
                var startupBox = new ComboBox
                {
                    Location = new Point(16, 680),
                    Size = new Size(260, 28),
                    DropDownStyle = ComboBoxStyle.DropDownList,
                    BackColor = PanelBg,
                    ForeColor = Fg,
                };
                startupBox.Items.AddRange(new object[] { "YouTube ホーム", "Twitch フォロー中" });
                startupBox.SelectedIndex = config.StartupView == "twitch-followed" ? 1 : 0;
                dialog.Controls.Add(startupBox);

                var saveButton = MakeButton("保存", 90);
                saveButton.Location = new Point(316, 725);
                saveButton.DialogResult = DialogResult.OK;
                dialog.Controls.Add(saveButton);
                dialog.AcceptButton = saveButton;
                var cancelButton = MakeButton("キャンセル", 100);
                cancelButton.Location = new Point(416, 725);
                cancelButton.DialogResult = DialogResult.Cancel;
                dialog.Controls.Add(cancelButton);

                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    string token = tokenBox.Text.Trim();
                    if (token.StartsWith("oauth:")) token = token.Substring(6);
                    config.CookieBrowser = browserBox.SelectedIndex switch
                    {
                        1 => "firefox",
                        2 => "chrome",
                        3 => "edge",
                        _ => "",
                    };
                    config.StartupView = startupBox.SelectedIndex == 1 ? "twitch-followed" : "youtube-home";
                    config.Username = userBox.Text.Trim().ToLower();
                    config.Token = token;
                    config.ClientId = clientBox.Text.Trim();
                    SaveConfig();
                    SetStatus("Twitch設定を保存しました。");
                    if (!string.IsNullOrEmpty(chatChannel)) ConnectChat(chatChannel);
                    _ = RefreshLiveListAsync();
                }
            }
        }
    }
}
