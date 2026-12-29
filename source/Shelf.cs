using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

sealed partial class Shelf : Form
{
    enum Edge { Left, Right, Top, Bottom }
    enum Mode { Idle, Handle, Moving, File, Export }

    const int WM_SETTINGCHANGE = 0x001A;
    const int WM_DISPLAYCHANGE = 0x007E;
    const int SPI_SETWORKAREA = 0x002F;

    Edge edge = Edge.Right;
    Mode mode;
    Rectangle area = Screen.PrimaryScreen.WorkingArea;
    double fraction = .43;
    bool expanded, dropping, modal, desktopDrop;
    DragDropEffects lastDragEffect;
    Point start;
    Rectangle grip, body;
    int first, selected = -1, hover = -1, wheel, pending;
    FileSystemInfo[] files;
    FileSystemInfo pressed;
    readonly Bank bank;
    readonly string settings;
    readonly string desktopDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    readonly Timer timer = new Timer { Interval = 80 };
    readonly Timer animation = new Timer { Interval = 15 };
    readonly Stopwatch motion = new Stopwatch();
    double openness, origin;
    readonly ContextMenuStrip menu = new ContextMenuStrip();
    readonly HashSet<string> inFlight = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    long leaveAtTicks;
    Task queue = Task.FromResult(0);

    bool Vertical { get { return edge == Edge.Left || edge == Edge.Right; } }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x80; return cp; }
    }

    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [STAThread] static void Main() {
        SetProcessDPIAware();
        Application.EnableVisualStyles();
        bool unique;
        using (var mutex = new System.Threading.Mutex(true, "Local\\FileBank_109D7E", out unique)) {
            if (!unique) return;
            try {
                string root = Path.Combine(Application.StartupPath, "FileBankData");
                Application.Run(new Shelf(root));
            } catch (Exception ex) { MessageBox.Show(ex.Message, "File Bank"); }
        }
    }

    internal Shelf(string root) {
        Directory.CreateDirectory(root);
        settings = Path.Combine(root, "dock.txt");
        bank = new Bank(Path.Combine(root, "Files"));
        files = bank.Load();
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Text = "File Bank";
        ShowInTaskbar = false;
        TopMost = DoubleBuffered = AllowDrop = true;
        BackColor = Color.Black;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
        if (File.Exists(settings)) {
            var a = File.ReadAllLines(settings);
            int side, pos;
            if (a.Length == 3 && int.TryParse(a[0], out side) && side >= 0 && side <= 3 &&
                int.TryParse(a[1], out pos) && pos >= 0 && pos <= 10000) {
                edge = (Edge)side;
                fraction = pos / 10000.0;
                var screen = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == a[2]);
                if (screen != null) area = screen.WorkingArea;
            }
        }
        Arrange();
        animation.Tick += delegate {
            double elapsed = Math.Min(1, motion.Elapsed.TotalMilliseconds / (expanded ? 310 : 230));
            double eased = expanded ? 1 - Math.Pow(1 - elapsed, 3) : elapsed * elapsed * (3 - 2 * elapsed);
            openness = origin + ((expanded ? 1 : 0) - origin) * eased;
            if (elapsed >= 1) {
                animation.Stop();
                motion.Stop();
                openness = expanded ? 1 : 0;
            }
            Arrange();
            Update();
        };
        timer.Tick += delegate {
            if (!expanded && !dropping) {
                timer.Stop();
                return;
            }
            if (mode != Mode.Idle || menu.Visible || modal || dropping) return;
            Point pt = PointToClient(Cursor.Position);
            if (Bounds.Contains(Cursor.Position) && (Region == null || Region.IsVisible(pt))) {
                leaveAtTicks = DeadlineTicks(400);
                return;
            }
            if (expanded && Stopwatch.GetTimestamp() >= leaveAtTicks) Expand(false);
        };
        Task.Run(delegate {
            try {
                bank.CleanupArchive(TimeSpan.FromDays(7), 32);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        });
        FormClosing += (s, e) => {
            if (pending > 0 && e.CloseReason == CloseReason.UserClosing) {
                e.Cancel = true;
                ShowError("Finishing copies first.");
            }
        };
        FormClosed += delegate {
            animation.Dispose();
            timer.Dispose();
            menu.Dispose();
        };
    }

    static long DeadlineTicks(int milliseconds) {
        return Stopwatch.GetTimestamp() + (Stopwatch.Frequency * milliseconds) / 1000;
    }

    protected override void OnPaintBackground(PaintEventArgs e) {
        // OnPaint fills the full region with Color.Black; skipping redundant background erase keeps frames smooth.
    }

    protected override void WndProc(ref Message m) {
        base.WndProc(ref m);
        if (m.Msg == WM_DISPLAYCHANGE || (m.Msg == WM_SETTINGCHANGE && m.WParam.ToInt32() == SPI_SETWORKAREA)) {
            if (IsHandleCreated && !IsDisposed) RefreshWorkingArea();
        }
    }

    void RefreshWorkingArea() {
        Rectangle nextArea = Screen.FromRectangle(Bounds).WorkingArea;
        if (nextArea != area) {
            area = nextArea;
            Arrange();
        }
    }

    void Expand(bool show) {
        leaveAtTicks = DeadlineTicks(450);
        if (show) timer.Start();
        else timer.Stop();
        if (expanded == show) return;
        expanded = show; hover = -1;
        origin = openness;
        motion.Restart();
        animation.Start();
    }

    void ShowError(string message) {
        modal = true;
        try { MessageBox.Show(this, message, "File Bank", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        finally { modal = false; }
    }

    void RefreshFiles() {
        RefreshFiles(false);
    }

    void RefreshFiles(bool keepScroll) {
        files = bank.Load();
        Arrange();
        if (keepScroll) {
            int maxFirst = Math.Max(0, files.Length - CardCount);
            if (first > maxFirst) first = maxFirst;
            if (first < 0) first = 0;
        } else {
            first = 0;
        }
        selected = hover = -1;
        Invalidate();
    }

    async void Import(string[] paths) {
        if (paths == null || paths.Length == 0) return;
        Expand(true); pending += paths.Length; Invalidate();
        int errors = 0;
        string error = null;
        var previous = queue;
        queue = Task.Run(async delegate {
            await previous;
            foreach (var path in paths) {
                try { bank.Add(path); }
                catch (Exception ex) { errors++; error = ex.Message; }
                if (!IsDisposed) BeginInvoke((Action)delegate { pending--; Invalidate(); });
            }
        });
        await queue;
        if (IsDisposed) return;
        RefreshFiles(false);
        if (errors > 0) ShowError(errors + " item(s) skipped.\n" + error);
    }

    async void ExportToDesktopAsync(FileSystemInfo item) {
        if (item == null || !inFlight.Add(item.FullName)) return;
        pending++;
        Invalidate();
        string error = null;
        var previous = queue;
        string targetDir = desktopDirectory;
        queue = Task.Run(async delegate {
            await previous;
            try {
                Export.CopyUniqueAtomic(item, targetDir);
                bank.Remove(item);
            } catch (Exception ex) {
                error = ex.Message;
            }
        });
        await queue;
        inFlight.Remove(item.FullName);
        if (IsDisposed) return;
        pending--;
        RefreshFiles(true);
        if (error != null) ShowError(error);
    }

    void Paste() {
        try { Import(Clipboard.GetFileDropList().Cast<string>().ToArray()); }
        catch (Exception e) { ShowError(e.Message); }
    }

    protected override void OnDragEnter(DragEventArgs e) {
        if (mode == Mode.Export || !e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effect = DragDropEffects.None; return; }
        e.Effect = e.AllowedEffect & DragDropEffects.Copy;
        dropping = e.Effect != DragDropEffects.None;
        if (dropping) Expand(true);
        Invalidate();
    }
    protected override void OnDragOver(DragEventArgs e) { e.Effect = dropping ? e.AllowedEffect & DragDropEffects.Copy : DragDropEffects.None; }
    protected override void OnDragLeave(EventArgs e) {
        dropping = false;
        leaveAtTicks = DeadlineTicks(260);
        if (expanded) timer.Start();
        Invalidate();
    }
    protected override void OnDragDrop(DragEventArgs e) {
        bool accepted = dropping && (e.AllowedEffect & DragDropEffects.Copy) != 0;
        e.Effect = accepted ? DragDropEffects.Copy : DragDropEffects.None;
        dropping = false; Invalidate();
        if (accepted) Import(e.Data.GetData(DataFormats.FileDrop) as string[]);
    }

    protected override void OnGiveFeedback(GiveFeedbackEventArgs gfbevent) {
        if (mode == Mode.Export) lastDragEffect = gfbevent.Effect;
        base.OnGiveFeedback(gfbevent);
    }

    protected override void OnQueryContinueDrag(QueryContinueDragEventArgs qcdevent) {
        if (mode == Mode.Export && qcdevent != null && qcdevent.Action == DragAction.Drop && !qcdevent.EscapePressed) {
            if ((lastDragEffect & DragDropEffects.Copy) != 0 && Export.IsDesktopBackground(Cursor.Position)) {
                desktopDrop = true;
                qcdevent.Action = DragAction.Cancel;
                return;
            }
        }
        base.OnQueryContinueDrag(qcdevent);
    }

    void Copy(FileSystemInfo f) {
        try { Clipboard.SetFileDropList(new StringCollection { f.FullName }); }
        catch (Exception e) { ShowError(e.Message); }
    }

    void Reveal(FileSystemInfo f) {
        try { Process.Start("explorer.exe", "/select,\"" + f.FullName + "\""); }
        catch (Exception e) { ShowError(e.Message); }
    }

    void Remove(FileSystemInfo f) {
        if (f == null || inFlight.Contains(f.FullName)) return;
        modal = true;
        try {
            if (MessageBox.Show(this, "Delete the bank copy of " + f.Name + "?\nThe original is untouched.", "File Bank",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes) {
                bank.Remove(f); RefreshFiles(true);
            }
        } catch (Exception e) {
            MessageBox.Show(this, e.Message, "File Bank", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { modal = false; }
    }

    void MenuAt(Point p, int i) {
        menu.Items.Clear();
        if (i >= 0) {
            var f = files[i];
            menu.Items.Add("Copy item", null, (s, e) => Copy(f));
            menu.Items.Add("Show in Explorer", null, (s, e) => Reveal(f));
            var removeItem = menu.Items.Add("Remove from bank", null, (s, e) => Remove(f));
            if (inFlight.Contains(f.FullName)) removeItem.Enabled = false;
            menu.Items.Add(new ToolStripSeparator());
        }
        menu.Items.Add("Paste items", null, (s, e) => Paste());
        var archived = bank.LoadArchived();
        if (archived.Length > 0) {
            var restoreMenu = new ToolStripMenuItem("Restore removed");
            int limit = Math.Min(10, archived.Length);
            for (int k = 0; k < limit; k++) {
                var entry = archived[k];
                restoreMenu.DropDownItems.Add(entry.Name, null, (s, e) => {
                    try { bank.Restore(entry); RefreshFiles(false); }
                    catch (Exception ex) { ShowError(ex.Message); }
                });
            }
            restoreMenu.DropDownItems.Add(new ToolStripSeparator());
            restoreMenu.DropDownItems.Add("Clear archive", null, async (s, e) => {
                try { await Task.Run(() => bank.ClearArchive()); }
                catch (Exception ex) { if (!IsDisposed) ShowError(ex.Message); }
            });
            menu.Items.Add(restoreMenu);
        }
        menu.Items.Add("Exit File Bank", null, (s, e) => Close());
        menu.Show(this, p);
    }

    protected override void OnMouseEnter(EventArgs e) {
        if (mode == Mode.Idle && !dropping && MouseButtons == MouseButtons.None) Expand(true);
    }

    protected override void OnMouseLeave(EventArgs e) {
        if (hover != -1) { hover = -1; Invalidate(); }
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e) {
        Activate(); Focus();
        int i = Hit(e.Location);
        if (e.Button == MouseButtons.Right) { MenuAt(e.Location, i); return; }
        if (e.Button != MouseButtons.Left) return;
        start = Cursor.Position;
        if (!expanded || animation.Enabled || RailHit(e.Location) || i < 0) mode = Mode.Handle;
        else {
            selected = i; pressed = files[i]; mode = Mode.File; Invalidate();
            if (e.Clicks == 2) { mode = Mode.Idle; Reveal(pressed); }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e) {
        var pt = Cursor.Position;
        if (mode == Mode.Moving) { MoveTo(pt); return; }
        if (Math.Abs(start.X - pt.X) + Math.Abs(start.Y - pt.Y) > 6 && e.Button == MouseButtons.Left) {
            if (mode == Mode.Handle) { mode = Mode.Moving; Expand(false); MoveTo(pt); return; }
            if (mode == Mode.File) {
                var draggedItem = pressed;
                if (draggedItem != null) draggedItem.Refresh();
                if (draggedItem == null || !draggedItem.Exists || inFlight.Contains(draggedItem.FullName)) {
                    mode = Mode.Idle;
                    return;
                }

                mode = Mode.Export;
                desktopDrop = false;
                lastDragEffect = DragDropEffects.None;
                DragDropEffects result = DragDropEffects.None;
                try {
                    result = DoDragDrop(new DataObject(DataFormats.FileDrop, new[] { draggedItem.FullName }), DragDropEffects.Copy);
                } finally {
                    mode = Mode.Idle;
                    pressed = null;
                    if (!IsDisposed) {
                        leaveAtTicks = DeadlineTicks(400);
                        if (expanded) timer.Start();
                    }
                }

                if (IsDisposed) return;

                if (desktopDrop) {
                    ExportToDesktopAsync(draggedItem);
                } else if ((result & DragDropEffects.Copy) != 0) {
                    // Accepted non-Desktop drop: logically archive in place via marker so the path stays stable for async reads.
                    try {
                        bank.Archive(draggedItem);
                        RefreshFiles(true);
                    } catch (Exception ex) {
                        ShowError(ex.Message);
                    }
                }
                return;
            }
        }
        int i = Hit(e.Location);
        if (i != hover) { hover = i; Invalidate(); }
        Cursor nextCursor = RailHit(e.Location) ? Cursors.SizeAll : (i >= 0 ? Cursors.Hand : Cursors.Default);
        if (Cursor != nextCursor) Cursor = nextCursor;
    }

    protected override void OnMouseUp(MouseEventArgs e) {
        if (mode == Mode.Moving) {
            try { File.WriteAllLines(settings, new[] { ((int)edge).ToString(), ((int)Math.Round(fraction * 10000)).ToString(), Screen.FromRectangle(Bounds).DeviceName }); }
            catch (Exception ex) { ShowError("Could not save position: " + ex.Message); }
        } else if (mode == Mode.Handle) Expand(true);
        mode = Mode.Idle;
    }

    protected override void OnMouseCaptureChanged(EventArgs e) {
        if (!Capture && MouseButtons != MouseButtons.None && mode != Mode.Export) mode = Mode.Idle;
        base.OnMouseCaptureChanged(e);
    }

    protected override void OnMouseWheel(MouseEventArgs e) {
        Expand(true); wheel += e.Delta;
        first = Math.Max(0, Math.Min(files.Length - CardCount, first - wheel / 120));
        wheel %= 120; hover = Hit(e.Location); Invalidate();
    }

    protected override bool ProcessCmdKey(ref Message m, Keys keys) {
        if (keys == Keys.Escape) Expand(false);
        else if (keys == (Keys.Control | Keys.V)) Paste();
        else if (selected >= 0 && selected < files.Length && keys == (Keys.Control | Keys.C)) Copy(files[selected]);
        else if (selected >= 0 && selected < files.Length && keys == Keys.Delete) Remove(files[selected]);
        else return base.ProcessCmdKey(ref m, keys);
        return true;
    }
}
