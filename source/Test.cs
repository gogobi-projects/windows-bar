using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

class Test {
    static Form f;
    static Type t = Assembly.LoadFrom("FileBank.exe").GetType("Shelf");
    static BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
    static void Run(string name, params object[] args) { t.GetMethod(name, flags).Invoke(f, args); }
    static object Get(string name) { return t.GetField(name, flags).GetValue(f); }
    static int Prop(string name) { return (int)t.GetProperty(name, flags).GetValue(f, null); }
    static void Check(bool success, string msg) { if (!success) throw new Exception(msg); Console.WriteLine(msg + " OK"); }
    static void Pump(int ms) {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < ms) { Application.DoEvents(); Thread.Sleep(5); }
    }
    static void Snap(string name) { using (var bmp = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(bmp, f.ClientRectangle); bmp.Save("work\\" + name + ".png"); } }
    static void Open(string path) { f = (Form)Activator.CreateInstance(t, flags, null, new object[] { path }, null); f.Show(); Application.DoEvents(); }

    [STAThread] static void Main() {
        Application.EnableVisualStyles();
        string root = Path.GetFullPath(@"work\ui" + Guid.NewGuid().ToString("N"));
        Open(root);
        Rectangle a = Screen.PrimaryScreen.WorkingArea;
        Console.WriteLine(f.Bounds);
        Check(f.Width == 18 && f.Height == 160 && f.Right == a.Right, "Right rail 18x160");

        Run("OnMouseEnter", EventArgs.Empty); Pump(85);
        Check(f.Width > 18 && f.Right == a.Right, "Empty hover transition");
        Pump(270);
        Check(f.Width >= 26 && f.Width <= 40 && f.Right == a.Right, "Slight empty expansion (" + f.Width + ")");
        Snap("empty");

        Run("Expand", false); Pump(280);
        Check(f.Width == 18 && f.Height == 160, "Collapse");

        string folder = Directory.CreateDirectory(Path.Combine(root, "Trip photos")).FullName;
        var folderDrop = new DragEventArgs(new DataObject(DataFormats.FileDrop, new[] { folder }), 0, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
        Run("OnDragEnter", folderDrop); Pump(95);
        Check(f.Width > 18, "Folder drag transition");
        Pump(460);
        Check(f.Width > 18 && (bool)Get("dropping"), "Stays open during drag");
        Run("OnDragDrop", folderDrop);
        for (int i = 0; i < 100 && ((FileSystemInfo[])Get("files")).Length == 0; i++) { Application.DoEvents(); Thread.Sleep(20); }
        Pump(350);
        Check(((FileSystemInfo[])Get("files")).Length == 1 && ((FileSystemInfo[])Get("files"))[0] is DirectoryInfo, "Folder drop");
        Check(f.Width > 45 && Prop("CardCount") == 1, "Folder expanded");
        Snap("folder");

        string[] names = new string[15];
        for (int i = 0; i < names.Length; i++) {
            names[i] = Path.Combine(root, "Research notes " + i + ".txt");
            File.WriteAllText(names[i], "Contents " + i);
        }
        var data = new DataObject(DataFormats.FileDrop, names);
        var drop = new DragEventArgs(data, 0, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
        Run("OnDragEnter", drop); Check(drop.Effect == DragDropEffects.Copy, "Drop copy");
        Run("OnDragDrop", drop);
        for (int i = 0; i < 100 && ((FileSystemInfo[])Get("files")).Length == 1; i++) { Application.DoEvents(); Thread.Sleep(20); }
        Run("Expand", true); Pump(350);
        Check(((FileSystemInfo[])Get("files")).Length == 16 && Prop("CardCount") == 3, "Import 16 items");

        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, 40, 80, -120));
        Check((int)Get("first") == 1, "Wheel scroll down 1");
        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, 40, 80, -120));
        Check((int)Get("first") == 2, "Wheel scroll down 2");
        Run("OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, 40, 80, 120));
        Check((int)Get("first") == 1, "Wheel scroll up 1");
        Snap("full");

        Run("Expand", false); Pump(280);
        Point[] edges = {
            new Point(a.Left, a.Top + a.Height / 2),
            new Point(a.Left + a.Width / 2, a.Top),
            new Point(a.Left + a.Width / 2, a.Bottom - 1),
            new Point(a.Right - 1, a.Top + a.Height / 2)
        };
        for (int idx = 0; idx < edges.Length; idx++) {
            Point pt = edges[idx];
            bool vert = idx == 0 || idx == 3;
            Run("MoveTo", pt);
            Check(f.Bounds.Contains(pt) && f.Width == (vert ? 18 : 160) && f.Height == (vert ? 160 : 18), "Dock edge " + pt);
            Run("Expand", true); Pump(350);
            Check(f.Bounds.Contains(pt) && a.Contains(f.Bounds), "Expanded fits " + pt);
            Run("Expand", false); Pump(280);
        }

        Point[] corners = {
            new Point(a.Left, a.Top),
            new Point(a.Right - 1, a.Top),
            new Point(a.Left, a.Bottom - 1),
            new Point(a.Right - 1, a.Bottom - 1)
        };
        Point[] inCorner = {
            new Point(4, 4),
            new Point(-5, 4),
            new Point(4, -5),
            new Point(-5, -5)
        };
        Point[] outCorner = {
            new Point(-5, -5),
            new Point(4, -5),
            new Point(-5, 4),
            new Point(4, 4)
        };
        for (int idx = 0; idx < corners.Length; idx++) {
            Point pt = corners[idx];
            Run("MoveTo", pt);
            Check(f.Bounds.Contains(pt) && f.Width >= 65 && f.Width <= 100 && f.Height >= 65 && f.Height <= 100, "Half-wrapped corner " + f.Size + " at " + pt);
            Point inside = new Point(inCorner[idx].X < 0 ? f.Width + inCorner[idx].X : inCorner[idx].X, inCorner[idx].Y < 0 ? f.Height + inCorner[idx].Y : inCorner[idx].Y);
            Point outside = new Point(outCorner[idx].X < 0 ? f.Width + outCorner[idx].X : outCorner[idx].X, outCorner[idx].Y < 0 ? f.Height + outCorner[idx].Y : outCorner[idx].Y);
            Check(f.Region != null && f.Region.IsVisible(inside) && !f.Region.IsVisible(outside), "Corner L region " + pt);
            if (idx == 3) Snap("corner");
            Run("Expand", true); Pump(350);
            Check(f.Bounds.Contains(pt) && a.Contains(f.Bounds), "Corner expanded fits " + pt);
            Run("Expand", false); Pump(280);
        }

        f.Close();
        Open(root);
        Check(((FileSystemInfo[])Get("files")).Length == 16, "Restart");
        f.Close();
    }
}
