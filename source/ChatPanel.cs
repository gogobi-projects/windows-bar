using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class ChatPanel : Form
{
    internal const int PanelWidth = 400;
    internal const int PanelHeight = 580;

    static readonly string[] Providers = new string[] { "Codex", "Claude", "Gemini", "Antigravity" };

    const int CornerRadius = 14;
    const int DwmWindowCornerPreference = 33;
    const int DwmBorderColor = 34;
    const int DwmRoundCorners = 2;
    const int EmSetCueBanner = 0x1501;

    static readonly Color ColorOuterBlack = Color.Black;
    static readonly Color ColorSurface = Color.FromArgb(15, 15, 18);
    static readonly Color ColorSurfaceRaised = Color.FromArgb(22, 22, 26);
    static readonly Color ColorInputBg = Color.FromArgb(26, 26, 31);
    static readonly Color ColorTranscriptBg = Color.FromArgb(12, 12, 15);
    static readonly Color ColorDivider = Color.FromArgb(38, 38, 44);
    static readonly Color ColorBorder = Color.FromArgb(52, 52, 60);
    static readonly Color ColorTextPrimary = Color.FromArgb(244, 244, 246);
    static readonly Color ColorTextSecondary = Color.FromArgb(172, 172, 180);
    static readonly Color ColorTextMuted = Color.FromArgb(118, 118, 128);
    static readonly Color ColorButtonHover = Color.FromArgb(40, 40, 47);
    static readonly Color ColorPrimaryButtonBg = Color.FromArgb(242, 242, 245);
    static readonly Color ColorPrimaryButtonFg = Color.FromArgb(12, 12, 14);
    static readonly Color ColorErrorText = Color.FromArgb(228, 160, 160);

    enum PanelState
    {
        Idle,
        Busy
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

    readonly Func<string, bool> isInstalledFn;
    readonly Func<string, string, string, string, string, CancellationToken, Task<MiniReply>> askAsyncFn;
    readonly Func<string, CancellationToken, Task<string>> readQuotaAsyncFn;
    readonly string defaultScratchFolder;

    readonly Font headerFont;
    readonly Font bodyFont;
    readonly Font smallFont;
    readonly Font boldSmallFont;
    readonly Font monoSmallFont;
    readonly ToolTip tip;

    readonly TableLayoutPanel layout;
    readonly Panel headerPanel;
    readonly Button backButton;
    readonly Label titleLabel;
    readonly Button newButton;

    readonly Panel configPanel;
    readonly ComboBox providerCombo;
    readonly Panel modelFrame;
    readonly TextBox modelBox;
    readonly Label folderLabel;
    readonly Button folderButton;

    readonly Panel quotaPanel;
    readonly Label quotaLabel;
    readonly Button refreshQuotaButton;

    readonly Panel installBanner;
    readonly Label installLabel;

    readonly Panel transcriptPanel;
    readonly RichTextBox transcriptBox;
    readonly Label emptyTranscriptLabel;

    readonly Panel turnUsagePanel;
    readonly Label turnUsageLabel;

    readonly Panel promptPanel;
    readonly Panel promptFrame;
    readonly TextBox promptBox;
    readonly Label promptPlaceholderLabel;
    readonly Button sendCancelButton;

    PanelState state = PanelState.Idle;
    string currentProvider = Providers[0];
    string currentModel = string.Empty;
    string currentFolder;
    string sessionId;
    bool providerInstalled = true;
    bool hasShownOnce;
    bool quotaDirtyOnShow = true;
    bool transcriptHasEntries;
    bool modalDialogOpen;
    bool dwmRounded;
    string lastTurnUsage = string.Empty;

    CancellationTokenSource askCts;
    long askGeneration;
    CancellationTokenSource quotaCts;
    long quotaGeneration;

    public ChatPanel()
        : this(MiniProvider.IsInstalled, MiniProvider.AskAsync, MiniQuota.ReadAsync, GetDefaultScratchFolder())
    {
    }

    internal ChatPanel(
        Func<string, bool> isInstalled,
        Func<string, string, string, string, string, CancellationToken, Task<MiniReply>> askAsync,
        Func<string, CancellationToken, Task<string>> readQuotaAsync,
        string defaultWorkspaceFolder)
    {
        if (isInstalled == null) throw new ArgumentNullException("isInstalled");
        if (askAsync == null) throw new ArgumentNullException("askAsync");
        if (readQuotaAsync == null) throw new ArgumentNullException("readQuotaAsync");

        isInstalledFn = isInstalled;
        askAsyncFn = askAsync;
        readQuotaAsyncFn = readQuotaAsync;
        defaultScratchFolder = string.IsNullOrWhiteSpace(defaultWorkspaceFolder)
            ? GetDefaultScratchFolder()
            : Path.GetFullPath(defaultWorkspaceFolder);
        currentFolder = defaultScratchFolder;

        headerFont = new Font("Segoe UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel);
        bodyFont = new Font("Segoe UI", 12.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        smallFont = new Font("Segoe UI", 11f, FontStyle.Regular, GraphicsUnit.Pixel);
        boldSmallFont = new Font("Segoe UI", 11f, FontStyle.Bold, GraphicsUnit.Pixel);
        monoSmallFont = new Font("Consolas", 11f, FontStyle.Regular, GraphicsUnit.Pixel);
        tip = new ToolTip();

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(PanelWidth, PanelHeight);
        MinimumSize = new Size(PanelWidth, PanelHeight);
        MaximumSize = new Size(PanelWidth, PanelHeight);
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        BackColor = ColorOuterBlack;
        ForeColor = ColorTextPrimary;
        Padding = new Padding(1);
        Text = "Mini Codex";

        layout = new TableLayoutPanel();
        layout.Dock = DockStyle.Fill;
        layout.ColumnCount = 1;
        layout.RowCount = 7;
        layout.Margin = new Padding(0);
        layout.Padding = new Padding(0);
        layout.BackColor = ColorSurface;
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 70f));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24f));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 84f));

        // 0: Header
        headerPanel = new Panel { Dock = DockStyle.Fill, BackColor = ColorSurface, Margin = new Padding(0) };
        headerPanel.Paint += DrawBottomDivider;

        backButton = CreateSubtleButton("← Back to files", 112, 26);
        backButton.Name = "BackToFilesButton";
        backButton.AccessibleName = "Back to files";
        backButton.Location = new Point(10, 7);
        backButton.Click += delegate { Hide(); };

        titleLabel = new Label
        {
            Name = "TitleLabel",
            Text = "Mini Codex",
            Font = headerFont,
            ForeColor = ColorTextPrimary,
            BackColor = ColorSurface,
            TextAlign = ContentAlignment.MiddleCenter,
            AutoSize = false,
            Location = new Point(128, 7),
            Size = new Size(142, 26)
        };

        newButton = CreateSubtleButton("New", 52, 26);
        newButton.Name = "NewSessionButton";
        newButton.AccessibleName = "New session";
        newButton.Location = new Point(336, 7);
        newButton.Click += delegate { StartNewSession(); };
        tip.SetToolTip(newButton, "Start a new conversation session");

        headerPanel.Controls.Add(backButton);
        headerPanel.Controls.Add(titleLabel);
        headerPanel.Controls.Add(newButton);

        // 1: Provider, model override, workspace folder
        configPanel = new Panel { Dock = DockStyle.Fill, BackColor = ColorSurface, Margin = new Padding(0) };
        configPanel.Paint += DrawBottomDivider;

        providerCombo = new ComboBox
        {
            Name = "ProviderComboBox",
            AccessibleName = "Provider",
            DropDownStyle = ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Flat,
            DrawMode = DrawMode.OwnerDrawFixed,
            BackColor = ColorInputBg,
            ForeColor = ColorTextPrimary,
            Font = bodyFont,
            ItemHeight = 20,
            Location = new Point(10, 8),
            Size = new Size(118, 26)
        };
        for (int i = 0; i < Providers.Length; i++)
            providerCombo.Items.Add(Providers[i]);
        providerCombo.SelectedIndex = 0;
        providerCombo.DrawItem += OnDrawProviderItem;
        providerCombo.SelectedIndexChanged += OnProviderChanged;

        modelFrame = new Panel
        {
            BackColor = ColorInputBg,
            Location = new Point(136, 8),
            Size = new Size(252, 26),
            Padding = new Padding(7, 5, 7, 3)
        };
        modelFrame.Paint += DrawControlBorder;

        modelBox = new TextBox
        {
            Name = "ModelTextBox",
            AccessibleName = "Model override",
            BorderStyle = BorderStyle.None,
            BackColor = ColorInputBg,
            ForeColor = ColorTextPrimary,
            Font = smallFont,
            Dock = DockStyle.Fill
        };
        modelBox.TextChanged += OnModelChanged;
        modelBox.KeyDown += OnModelKeyDown;
        modelBox.HandleCreated += delegate { ApplyModelCueBanner(); };
        modelFrame.Controls.Add(modelBox);

        folderLabel = new Label
        {
            Name = "WorkspaceLabel",
            AccessibleName = "Workspace folder",
            AutoEllipsis = true,
            BackColor = ColorSurfaceRaised,
            ForeColor = ColorTextSecondary,
            Font = smallFont,
            TextAlign = ContentAlignment.MiddleLeft,
            Location = new Point(10, 40),
            Size = new Size(298, 22),
            Padding = new Padding(6, 0, 6, 0)
        };
        folderLabel.Paint += DrawControlBorder;

        folderButton = CreateSubtleButton("Folder...", 74, 22);
        folderButton.Name = "ChooseFolderButton";
        folderButton.AccessibleName = "Choose workspace folder";
        folderButton.Location = new Point(314, 40);
        folderButton.Click += delegate { ChooseWorkspaceFolder(); };

        configPanel.Controls.Add(providerCombo);
        configPanel.Controls.Add(modelFrame);
        configPanel.Controls.Add(folderLabel);
        configPanel.Controls.Add(folderButton);

        // 2: Account quota / remaining & reset times
        quotaPanel = new Panel { Dock = DockStyle.Fill, BackColor = ColorSurfaceRaised, Margin = new Padding(0) };
        quotaPanel.Paint += DrawBottomDivider;

        quotaLabel = new Label
        {
            Name = "AccountUsageLabel",
            AccessibleName = "Account usage",
            AutoEllipsis = true,
            BackColor = ColorSurfaceRaised,
            ForeColor = ColorTextSecondary,
            Font = smallFont,
            TextAlign = ContentAlignment.MiddleLeft,
            Location = new Point(10, 4),
            Size = new Size(300, 24),
            Text = "Account: Not checked yet"
        };

        refreshQuotaButton = CreateSubtleButton("Refresh", 72, 22);
        refreshQuotaButton.Name = "RefreshQuotaButton";
        refreshQuotaButton.AccessibleName = "Refresh account usage";
        refreshQuotaButton.Location = new Point(316, 5);
        refreshQuotaButton.Click += delegate { RefreshAllProviderData(); };

        quotaPanel.Controls.Add(quotaLabel);
        quotaPanel.Controls.Add(refreshQuotaButton);

        // 3: Installation / login guidance banner
        installBanner = new Panel
        {
            Name = "InstallGuidanceBanner",
            Dock = DockStyle.Top,
            BackColor = Color.FromArgb(24, 24, 28),
            Margin = new Padding(0),
            Padding = new Padding(12, 6, 12, 8),
            AutoSize = true,
            Visible = false
        };
        installBanner.Paint += DrawBottomDivider;

        installLabel = new Label
        {
            Name = "InstallGuidanceLabel",
            AccessibleName = "Installation and login guidance",
            AutoSize = true,
            MaximumSize = new Size(PanelWidth - 26, 0),
            BackColor = Color.Transparent,
            ForeColor = ColorTextPrimary,
            Font = smallFont
        };
        installBanner.Controls.Add(installLabel);

        // 4: Transcript
        transcriptPanel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = ColorTranscriptBg,
            Margin = new Padding(0),
            Padding = new Padding(10, 8, 8, 6)
        };

        transcriptBox = new RichTextBox
        {
            Name = "TranscriptBox",
            AccessibleName = "Conversation transcript",
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None,
            ReadOnly = true,
            BackColor = ColorTranscriptBg,
            ForeColor = ColorTextPrimary,
            Font = bodyFont,
            ScrollBars = RichTextBoxScrollBars.Vertical,
            WordWrap = true,
            DetectUrls = false,
            HideSelection = false,
            TabStop = true
        };

        emptyTranscriptLabel = new Label
        {
            Name = "EmptyTranscriptLabel",
            Text = "Pick a provider and workspace folder, then ask a coding question below.",
            BackColor = ColorTranscriptBg,
            ForeColor = ColorTextMuted,
            Font = bodyFont,
            TextAlign = ContentAlignment.MiddleCenter,
            Dock = DockStyle.Fill
        };
        emptyTranscriptLabel.Click += delegate { FocusPrompt(); };

        transcriptPanel.Controls.Add(transcriptBox);
        transcriptPanel.Controls.Add(emptyTranscriptLabel);
        emptyTranscriptLabel.BringToFront();

        // 5: Per-turn usage bar
        turnUsagePanel = new Panel { Dock = DockStyle.Fill, BackColor = ColorSurface, Margin = new Padding(0) };
        turnUsagePanel.Paint += DrawTopDivider;

        turnUsageLabel = new Label
        {
            Name = "TurnUsageLabel",
            AccessibleName = "Last turn usage",
            AutoEllipsis = true,
            BackColor = ColorSurface,
            ForeColor = ColorTextMuted,
            Font = monoSmallFont,
            TextAlign = ContentAlignment.MiddleLeft,
            Location = new Point(10, 2),
            Size = new Size(PanelWidth - 22, 20),
            Text = "Turn usage: —"
        };
        turnUsagePanel.Controls.Add(turnUsageLabel);

        // 6: Prompt input + Send/Cancel
        promptPanel = new Panel { Dock = DockStyle.Fill, BackColor = ColorSurface, Margin = new Padding(0) };
        promptPanel.Paint += DrawTopDivider;

        promptFrame = new Panel
        {
            BackColor = ColorInputBg,
            Location = new Point(10, 10),
            Size = new Size(298, 62),
            Padding = new Padding(8, 7, 8, 7)
        };
        promptFrame.Paint += DrawControlBorder;

        promptBox = new TextBox
        {
            Name = "PromptTextBox",
            AccessibleName = "Prompt",
            Multiline = true,
            AcceptsReturn = true,
            BorderStyle = BorderStyle.None,
            BackColor = ColorInputBg,
            ForeColor = ColorTextPrimary,
            Font = bodyFont,
            ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill
        };
        promptBox.KeyDown += OnPromptKeyDown;
        promptBox.TextChanged += delegate { UpdatePromptPlaceholder(); UpdateUiState(); };

        promptPlaceholderLabel = new Label
        {
            Text = "Ask Mini Codex... (Enter to send, Shift+Enter for newline)",
            BackColor = ColorInputBg,
            ForeColor = ColorTextMuted,
            Font = smallFont,
            AutoSize = false,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.TopLeft
        };
        promptPlaceholderLabel.Click += delegate { FocusPrompt(); };

        promptFrame.Controls.Add(promptBox);
        promptFrame.Controls.Add(promptPlaceholderLabel);
        promptPlaceholderLabel.BringToFront();

        sendCancelButton = new Button
        {
            Name = "SendCancelButton",
            AccessibleName = "Send prompt",
            FlatStyle = FlatStyle.Flat,
            Font = boldSmallFont,
            Location = new Point(316, 10),
            Size = new Size(72, 62),
            TabStop = true,
            Cursor = Cursors.Hand
        };
        sendCancelButton.FlatAppearance.BorderSize = 1;
        sendCancelButton.Click += delegate { OnSendOrCancelClicked(); };

        promptPanel.Controls.Add(promptFrame);
        promptPanel.Controls.Add(sendCancelButton);

        layout.Controls.Add(headerPanel, 0, 0);
        layout.Controls.Add(configPanel, 0, 1);
        layout.Controls.Add(quotaPanel, 0, 2);
        layout.Controls.Add(installBanner, 0, 3);
        layout.Controls.Add(transcriptPanel, 0, 4);
        layout.Controls.Add(turnUsagePanel, 0, 5);
        layout.Controls.Add(promptPanel, 0, 6);

        Controls.Add(layout);

        UpdateFolderLabel();
        UpdateUiState();
    }

    internal string SelectedProvider { get { return currentProvider; } }
    internal string ModelOverride { get { return currentModel; } }
    internal string WorkspaceFolder { get { return currentFolder; } }
    internal string SessionId { get { return sessionId; } }
    internal string TranscriptText { get { return transcriptBox.Text; } }
    internal string AccountUsageText { get { return quotaLabel.Text; } }
    internal string TurnUsageText { get { return turnUsageLabel.Text; } }
    internal bool InstallGuidanceVisible { get { return installBanner.Visible; } }
    internal bool IsBusy { get { return state == PanelState.Busy; } }

    static string GetDefaultScratchFolder()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = Path.GetTempPath();
        return Path.Combine(localAppData, "FileBank", "MiniCodexScratch");
    }

    static string NormalizeProvider(string provider)
    {
        if (!string.IsNullOrWhiteSpace(provider))
        {
            for (int i = 0; i < Providers.Length; i++)
            {
                if (string.Equals(Providers[i], provider.Trim(), StringComparison.OrdinalIgnoreCase))
                    return Providers[i];
            }
        }
        return Providers[0];
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyWindowRounding();
        ApplyModelCueBanner();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible || IsDisposed || Disposing) return;

        EnsureDefaultScratchExists();
        if (!hasShownOnce || quotaDirtyOnShow)
        {
            hasShownOnce = true;
            quotaDirtyOnShow = false;
            RefreshAllProviderData();
        }
        FocusPrompt();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (dwmRounded) return;

        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        RectangleF rect = new RectangleF(0.5f, 0.5f, ClientSize.Width - 1f, ClientSize.Height - 1f);
        using (GraphicsPath path = MakeRoundedRect(rect, CornerRadius))
        using (Pen pen = new Pen(ColorBorder, 1f))
        {
            e.Graphics.DrawPath(pen, path);
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape && !modalDialogOpen && !providerCombo.DroppedDown)
        {
            Hide();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CancelAskRequest();
            CancelQuotaRequest();
            if (Region != null)
            {
                Region.Dispose();
                Region = null;
            }
            tip.Dispose();
            headerFont.Dispose();
            bodyFont.Dispose();
            smallFont.Dispose();
            boldSmallFont.Dispose();
            monoSmallFont.Dispose();
        }
        base.Dispose(disposing);
    }

    void ApplyWindowRounding()
    {
        if (!IsHandleCreated || IsDisposed) return;

        dwmRounded = false;
        try
        {
            int pref = DwmRoundCorners;
            if (DwmSetWindowAttribute(Handle, DwmWindowCornerPreference, ref pref, sizeof(int)) == 0)
            {
                int borderColorRef = ColorBorder.R | (ColorBorder.G << 8) | (ColorBorder.B << 16);
                DwmSetWindowAttribute(Handle, DwmBorderColor, ref borderColorRef, sizeof(int));
                dwmRounded = true;
                if (Region != null)
                {
                    Region.Dispose();
                    Region = null;
                }
                return;
            }
        }
        catch
        {
            dwmRounded = false;
        }

        RectangleF bounds = new RectangleF(0f, 0f, ClientSize.Width, ClientSize.Height);
        using (GraphicsPath path = MakeRoundedRect(bounds, CornerRadius))
        {
            Region old = Region;
            Region = new Region(path);
            if (old != null) old.Dispose();
        }
    }

    static GraphicsPath MakeRoundedRect(RectangleF r, float radius)
    {
        GraphicsPath path = new GraphicsPath();
        float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
        if (d <= 0.5f)
        {
            path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.Left, r.Top, d, d, 180f, 90f);
        path.AddArc(r.Right - d, r.Top, d, d, 270f, 90f);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90f, 90f);
        path.CloseFigure();
        return path;
    }

    Button CreateSubtleButton(string text, int width, int height)
    {
        Button b = new Button
        {
            Text = text,
            FlatStyle = FlatStyle.Flat,
            BackColor = ColorSurfaceRaised,
            ForeColor = ColorTextPrimary,
            Font = smallFont,
            Size = new Size(width, height),
            TextAlign = ContentAlignment.MiddleCenter,
            UseVisualStyleBackColor = false,
            Cursor = Cursors.Hand
        };
        b.FlatAppearance.BorderSize = 1;
        b.FlatAppearance.BorderColor = ColorBorder;
        b.FlatAppearance.MouseOverBackColor = ColorButtonHover;
        b.FlatAppearance.MouseDownBackColor = ColorBorder;
        return b;
    }

    void ApplyModelCueBanner()
    {
        if (modelBox.IsHandleCreated)
            SendMessage(modelBox.Handle, EmSetCueBanner, (IntPtr)1, "Model override (optional)");
    }

    void DrawBottomDivider(object sender, PaintEventArgs e)
    {
        Control c = sender as Control;
        if (c == null) return;
        using (Pen p = new Pen(ColorDivider, 1f))
            e.Graphics.DrawLine(p, 0, c.Height - 1, c.Width, c.Height - 1);
    }

    void DrawTopDivider(object sender, PaintEventArgs e)
    {
        Control c = sender as Control;
        if (c == null) return;
        using (Pen p = new Pen(ColorDivider, 1f))
            e.Graphics.DrawLine(p, 0, 0, c.Width, 0);
    }

    void DrawControlBorder(object sender, PaintEventArgs e)
    {
        Control c = sender as Control;
        if (c == null) return;
        using (Pen p = new Pen(ColorBorder, 1f))
            e.Graphics.DrawRectangle(p, 0, 0, c.Width - 1, c.Height - 1);
    }

    void OnDrawProviderItem(object sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= providerCombo.Items.Count) return;
        bool selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
        Color bg = selected ? ColorButtonHover : ColorInputBg;
        using (Brush back = new SolidBrush(bg))
            e.Graphics.FillRectangle(back, e.Bounds);

        string text = providerCombo.Items[e.Index].ToString();
        TextRenderer.DrawText(
            e.Graphics,
            text,
            bodyFont,
            new Rectangle(e.Bounds.X + 6, e.Bounds.Y, Math.Max(1, e.Bounds.Width - 8), e.Bounds.Height),
            ColorTextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }

    void OnProviderChanged(object sender, EventArgs e)
    {
        string next = NormalizeProvider(providerCombo.SelectedItem as string);
        if (string.Equals(next, currentProvider, StringComparison.Ordinal)) return;

        currentProvider = next;
        ResetSession();
        if (Visible)
        {
            quotaDirtyOnShow = false;
            RefreshAllProviderData();
        }
        else
        {
            quotaDirtyOnShow = true;
            RefreshInstallStatus();
        }
    }

    void OnModelChanged(object sender, EventArgs e)
    {
        string next = (modelBox.Text ?? string.Empty).Trim();
        if (string.Equals(next, currentModel, StringComparison.Ordinal)) return;

        currentModel = next;
        ResetSession();
    }

    void ChooseWorkspaceFolder()
    {
        EnsureDefaultScratchExists();
        modalDialogOpen = true;
        try
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "Choose workspace folder for Mini Codex";
                dlg.ShowNewFolderButton = true;
                if (Directory.Exists(currentFolder))
                    dlg.SelectedPath = currentFolder;

                if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                {
                    string chosen = Path.GetFullPath(dlg.SelectedPath);
                    if (!string.Equals(chosen, currentFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        currentFolder = chosen;
                        UpdateFolderLabel();
                        ResetSession();
                    }
                }
            }
        }
        finally
        {
            modalDialogOpen = false;
        }
    }

    void EnsureDefaultScratchExists()
    {
        if (string.Equals(currentFolder, defaultScratchFolder, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                Directory.CreateDirectory(defaultScratchFolder);
            }
            catch
            {
            }
        }
    }

    void UpdateFolderLabel()
    {
        bool isScratch = string.Equals(currentFolder, defaultScratchFolder, StringComparison.OrdinalIgnoreCase);
        string leaf = Path.GetFileName(currentFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(leaf)) leaf = currentFolder;
        folderLabel.Text = isScratch ? "Workspace: Scratch (private)" : "Workspace: " + leaf;
        tip.SetToolTip(folderLabel, currentFolder);
    }

    void StartNewSession()
    {
        ResetSession();
        transcriptBox.Clear();
        transcriptHasEntries = false;
        emptyTranscriptLabel.Visible = true;
        lastTurnUsage = string.Empty;
        turnUsageLabel.Text = "Turn usage: —";
        tip.SetToolTip(turnUsageLabel, string.Empty);
        UpdateUiState();
        FocusPrompt();
    }

    void ResetSession()
    {
        sessionId = null;
        if (state == PanelState.Busy)
        {
            CancelAskRequest();
            state = PanelState.Idle;
            AppendTranscriptBlock("System", "Previous request cancelled due to configuration change.", ColorTextMuted, false);
        }
        UpdateUiState();
    }

    void RefreshAllProviderData()
    {
        RefreshInstallStatus();
        StartQuotaRefresh();
    }

    void RefreshInstallStatus()
    {
        bool installed = false;
        try
        {
            installed = isInstalledFn(currentProvider);
        }
        catch
        {
            installed = false;
        }

        providerInstalled = installed;
        if (!installed)
        {
            installLabel.Text = GetInstallGuidance(currentProvider);
            installBanner.Visible = true;
        }
        else
        {
            installLabel.Text = string.Empty;
            installBanner.Visible = false;
        }
        UpdateUiState();
    }

    static string GetInstallGuidance(string provider)
    {
        if (string.Equals(provider, "Claude", StringComparison.OrdinalIgnoreCase))
            return "Claude CLI was not found. Install Claude Code CLI and sign in via terminal (claude auth login), then click Refresh.";
        if (string.Equals(provider, "Gemini", StringComparison.OrdinalIgnoreCase))
            return "Gemini CLI was not found. Install Gemini CLI and complete sign-in in a terminal, then click Refresh.";
        if (string.Equals(provider, "Antigravity", StringComparison.OrdinalIgnoreCase))
            return "Antigravity CLI was not found. Install Antigravity CLI and complete sign-in in a terminal, then click Refresh.";
        return "Codex CLI was not found. Install Codex CLI and sign in via terminal (codex login), then click Refresh.";
    }

    void CancelQuotaRequest()
    {
        Interlocked.Increment(ref quotaGeneration);
        if (quotaCts != null)
        {
            try { quotaCts.Cancel(); } catch { }
            quotaCts = null;
        }
    }

    async void StartQuotaRefresh()
    {
        CancelQuotaRequest();
        CancellationTokenSource cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        quotaCts = cts;
        long gen = Interlocked.Increment(ref quotaGeneration);
        string provider = currentProvider;

        quotaLabel.Text = "Account (" + provider + "): Checking...";
        quotaLabel.ForeColor = ColorTextMuted;
        tip.SetToolTip(quotaLabel, string.Empty);

        try
        {
            Task<string> task = readQuotaAsyncFn(provider, token);
            string quotaText = task == null ? null : await task;
            if (IsDisposed || Disposing || gen != Interlocked.Read(ref quotaGeneration) || token.IsCancellationRequested)
                return;

            string cleaned = NormalizeSingleLine(quotaText);
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                quotaLabel.Text = "Account (" + provider + "): Unavailable";
                quotaLabel.ForeColor = ColorTextMuted;
                tip.SetToolTip(quotaLabel, "No account quota or reset data was reported by this CLI.");
            }
            else
            {
                quotaLabel.Text = "Account: " + cleaned;
                quotaLabel.ForeColor = ColorTextSecondary;
                tip.SetToolTip(quotaLabel, quotaText.Trim());
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsDisposed || Disposing || gen != Interlocked.Read(ref quotaGeneration) || token.IsCancellationRequested)
                return;

            string detail = NormalizeSingleLine(ex.Message);
            quotaLabel.Text = string.IsNullOrWhiteSpace(detail)
                ? "Account (" + provider + "): Unavailable"
                : "Account: " + detail;
            quotaLabel.ForeColor = ColorTextMuted;
            tip.SetToolTip(quotaLabel, ex.Message ?? string.Empty);
        }
        finally
        {
            if (object.ReferenceEquals(quotaCts, cts))
                quotaCts = null;
            cts.Dispose();
        }
    }

    void CancelAskRequest()
    {
        Interlocked.Increment(ref askGeneration);
        if (askCts != null)
        {
            try { askCts.Cancel(); } catch { }
            askCts = null;
        }
    }

    void OnModelKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Control && e.KeyCode == Keys.A)
        {
            modelBox.SelectAll();
            e.SuppressKeyPress = true;
            e.Handled = true;
        }
    }

    void OnPromptKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Control && e.KeyCode == Keys.A)
        {
            promptBox.SelectAll();
            e.SuppressKeyPress = true;
            e.Handled = true;
            return;
        }

        if (e.KeyCode == Keys.Enter && !e.Shift && !e.Control && !e.Alt)
        {
            e.SuppressKeyPress = true;
            e.Handled = true;
            if (state == PanelState.Idle)
                SendPromptAsync();
        }
    }

    void OnSendOrCancelClicked()
    {
        if (state == PanelState.Busy)
        {
            CancelAskRequest();
            state = PanelState.Idle;
            AppendTranscriptBlock("System", "Request cancelled.", ColorTextMuted, false);
            UpdateUiState();
            FocusPrompt();
            return;
        }

        SendPromptAsync();
    }

    async void SendPromptAsync()
    {
        if (state == PanelState.Busy) return;

        string prompt = (promptBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(prompt))
        {
            FocusPrompt();
            return;
        }

        RefreshInstallStatus();
        if (!providerInstalled)
        {
            AppendTranscriptBlock("Notice", GetInstallGuidance(currentProvider), ColorErrorText, false);
            return;
        }

        EnsureDefaultScratchExists();

        promptBox.Clear();
        UpdatePromptPlaceholder();

        AppendTranscriptBlock("You", prompt, ColorTextPrimary, false);

        CancelAskRequest();
        CancellationTokenSource cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        askCts = cts;
        long gen = Interlocked.Increment(ref askGeneration);

        string provider = currentProvider;
        string model = currentModel;
        string folder = currentFolder;
        string reqSessionId = sessionId;

        state = PanelState.Busy;
        UpdateUiState();

        try
        {
            Task<MiniReply> task = askAsyncFn(provider, model, folder, prompt, reqSessionId, token);
            MiniReply reply = task == null ? null : await task;
            if (IsDisposed || Disposing || gen != Interlocked.Read(ref askGeneration) || token.IsCancellationRequested)
                return;

            if (reply == null)
            {
                AppendTranscriptBlock(provider, "No response returned.", ColorErrorText, false);
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(reply.SessionId))
                    sessionId = reply.SessionId.Trim();

                string replyText = string.IsNullOrWhiteSpace(reply.Text) ? "(empty response)" : reply.Text.TrimEnd();
                AppendTranscriptBlock(provider, replyText, ColorTextPrimary, false);

                if (!string.IsNullOrWhiteSpace(reply.Usage))
                {
                    string usageClean = NormalizeSingleLine(reply.Usage);
                    lastTurnUsage = usageClean;
                    turnUsageLabel.Text = "Turn usage: " + usageClean;
                    tip.SetToolTip(turnUsageLabel, reply.Usage.Trim());
                    AppendUsageNote(usageClean);
                }
                else
                {
                    lastTurnUsage = string.Empty;
                    turnUsageLabel.Text = "Turn usage: —";
                    tip.SetToolTip(turnUsageLabel, string.Empty);
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed && !Disposing && gen == Interlocked.Read(ref askGeneration))
                AppendTranscriptBlock("System", "Request cancelled.", ColorTextMuted, false);
        }
        catch (Exception ex)
        {
            if (IsDisposed || Disposing || gen != Interlocked.Read(ref askGeneration) || token.IsCancellationRequested)
                return;

            string msg = string.IsNullOrWhiteSpace(ex.Message) ? "Request failed." : ex.Message.Trim();
            AppendTranscriptBlock(provider + " error", msg + "\r\nCheck CLI login/installation or click Refresh.", ColorErrorText, false);
            RefreshInstallStatus();
        }
        finally
        {
            if (object.ReferenceEquals(askCts, cts))
                askCts = null;
            cts.Dispose();

            if (!IsDisposed && !Disposing && gen == Interlocked.Read(ref askGeneration))
            {
                state = PanelState.Idle;
                UpdateUiState();
                FocusPrompt();
            }
        }
    }

    void AppendTranscriptBlock(string speaker, string message, Color messageColor, bool mutedHeader)
    {
        if (!transcriptHasEntries)
        {
            transcriptHasEntries = true;
            emptyTranscriptLabel.Visible = false;
        }

        if (transcriptBox.TextLength > 0)
            AppendStyled("\r\n", ColorTextPrimary, bodyFont);

        AppendStyled(speaker + "\r\n", mutedHeader ? ColorTextMuted : ColorTextSecondary, boldSmallFont);
        AppendStyled((message ?? string.Empty) + "\r\n", messageColor, bodyFont);
        ScrollTranscriptToEnd();
    }

    void AppendUsageNote(string usage)
    {
        AppendStyled("Usage: " + usage + "\r\n", ColorTextMuted, monoSmallFont);
        ScrollTranscriptToEnd();
    }

    void AppendStyled(string text, Color color, Font font)
    {
        transcriptBox.SelectionStart = transcriptBox.TextLength;
        transcriptBox.SelectionLength = 0;
        transcriptBox.SelectionColor = color;
        transcriptBox.SelectionFont = font;
        transcriptBox.AppendText(text);
    }

    void ScrollTranscriptToEnd()
    {
        transcriptBox.SelectionStart = transcriptBox.TextLength;
        transcriptBox.ScrollToCaret();
    }

    static string NormalizeSingleLine(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string[] lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        string joined = string.Empty;
        for (int i = 0; i < lines.Length; i++)
        {
            string part = lines[i].Trim();
            if (part.Length == 0) continue;
            joined = joined.Length == 0 ? part : joined + " · " + part;
        }
        return joined;
    }

    void UpdatePromptPlaceholder()
    {
        promptPlaceholderLabel.Visible = string.IsNullOrEmpty(promptBox.Text);
    }

    void FocusPrompt()
    {
        if (Visible && promptBox.Enabled && promptBox.CanFocus)
            promptBox.Focus();
    }

    void UpdateUiState()
    {
        bool busy = state == PanelState.Busy;
        providerCombo.Enabled = !busy;
        modelBox.Enabled = !busy;
        folderButton.Enabled = !busy;
        newButton.Enabled = !busy;

        if (busy)
        {
            sendCancelButton.Text = "Cancel";
            sendCancelButton.AccessibleName = "Cancel request";
            sendCancelButton.BackColor = ColorSurfaceRaised;
            sendCancelButton.ForeColor = ColorTextPrimary;
            sendCancelButton.FlatAppearance.BorderColor = ColorBorder;
            sendCancelButton.FlatAppearance.MouseOverBackColor = ColorButtonHover;
            sendCancelButton.Enabled = true;
        }
        else
        {
            bool hasPrompt = !string.IsNullOrWhiteSpace(promptBox.Text);
            bool canSend = providerInstalled && hasPrompt;
            sendCancelButton.Text = "Send";
            sendCancelButton.AccessibleName = "Send prompt";
            sendCancelButton.BackColor = canSend ? ColorPrimaryButtonBg : ColorSurfaceRaised;
            sendCancelButton.ForeColor = canSend ? ColorPrimaryButtonFg : ColorTextMuted;
            sendCancelButton.FlatAppearance.BorderColor = canSend ? ColorPrimaryButtonBg : ColorBorder;
            sendCancelButton.FlatAppearance.MouseOverBackColor = canSend ? Color.White : ColorSurfaceRaised;
            sendCancelButton.Enabled = hasPrompt;
        }
    }
}
