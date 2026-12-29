using System;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

sealed partial class Shelf : Form
{
    enum Edge { Left, Right, Top, Bottom }
    enum Mode { Idle, Handle, Moving, File, Export }

    Edge edge = Edge.Right;
    Mode mode;
    Rectangle area = Screen.PrimaryScreen.WorkingArea;
    double fraction = .43;
    bool expanded, dropping, modal;
    Point start;
    Rectangle grip, body;
    int first, selected = -1, hover = -1, wheel, pending;
    FileSystemInfo[] files;
    FileSystemInfo pressed;
    readonly Bank bank;
    readonly string settings;
    readonly Timer timer = new Timer { Interval = 50 };
    readonly Timer animation = new Timer { Interval = 15 };
    readonly Stopwatch motion = new Stopwatch();
    double openness, origin;
    readonly ContextMenuStrip menu = new ContextMenuStrip();
    DateTime leaveAt;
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
            if (elapsed >= 1) { animation.Stop(); openness = expanded ? 1 : 0; }
            Arrange();
        };
        timer.Tick += delegate {
            if (mode != Mode.Idle || menu.Visible || modal || dropping) return;
            Point pt = PointToClient(Cursor.Position);
            if (Bounds.Contains(Cursor.Position) && (Region == null || Region.IsVisible(pt))) {
                leaveAt = DateTime.Now.AddMilliseconds(400);
                return;
            }
            if (expanded && DateTime.Now > leaveAt) Expand(false);
            if (!expanded && Screen.FromRectangle(Bounds).WorkingArea != area) {
                area = Screen.FromRectangle(Bounds).WorkingArea; Arrange();
            }
        };
        timer.Start();
        FormClosing += (s, e) => {
            if (pending > 0 && e.CloseReason == CloseReason.UserClosing) {
                e.Cancel = true;
                ShowError("Finishing copies first.");
            }
        };
        FormClosed += delegate { animation.Dispose(); timer.Dispose(); menu.Dispose(); };
    }

    static GraphicsPath Rounded(Rectangle r, int d) {
        var p = new GraphicsPath();
        d = Math.Min(d, Math.Min(r.Width, r.Height));
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.Left, r.Top, d, d, 180, 90); p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure(); return p;
    }

    void Expand(bool show) {
        leaveAt = DateTime.Now.AddMilliseconds(450);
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
        files = bank.Load(); Arrange(); first = 0; selected = hover = -1; Invalidate();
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
                BeginInvoke((Action)delegate { pending--; Invalidate(); });
            }
        });
        await queue;
        RefreshFiles();
        if (errors > 0) ShowError(errors + " item(s) skipped.\n" + error);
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
    protected override void OnDragLeave(EventArgs e) { dropping = false; leaveAt = DateTime.Now.AddMilliseconds(260); Invalidate(); }
    protected override void OnDragDrop(DragEventArgs e) {
        bool accepted = dropping && (e.AllowedEffect & DragDropEffects.Copy) != 0;
        e.Effect = accepted ? DragDropEffects.Copy : DragDropEffects.None;
        dropping = false; Invalidate();
        if (accepted) Import(e.Data.GetData(DataFormats.FileDrop) as string[]);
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
        modal = true;
        try {
            if (MessageBox.Show(this, "Delete the bank copy of " + f.Name + "?\nThe original is untouched.", "File Bank",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes) {
                bank.Remove(f); RefreshFiles();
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
            menu.Items.Add("Remove from bank", null, (s, e) => Remove(f));
            menu.Items.Add(new ToolStripSeparator());
        }
        menu.Items.Add("Paste items", null, (s, e) => Paste());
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
                mode = Mode.Export;
                try { DoDragDrop(new DataObject(DataFormats.FileDrop, new[] { pressed.FullName }), DragDropEffects.Copy); }
                finally { mode = Mode.Idle; }
                return;
            }
        }
        int i = Hit(e.Location);
        if (i != hover) { hover = i; Invalidate(); }
        Cursor = RailHit(e.Location) ? Cursors.SizeAll : (i >= 0 ? Cursors.Hand : Cursors.Default);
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
