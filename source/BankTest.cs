using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

class Test
{
    static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static void Main()
    {
        string test = Directory.CreateDirectory("work/test-" + Guid.NewGuid().ToString("N")).FullName;
        string root = Path.Combine(test, "bank");
        var bank = new Bank(root);
        var source = Path.Combine(test, "a.txt");
        File.WriteAllText(source, "first");
        File.SetAttributes(source, FileAttributes.ReadOnly);
        var a = bank.Add(source);
        Assert(new FileInfo(source).IsReadOnly, "source modified");
        File.SetAttributes(source, FileAttributes.Normal);
        File.WriteAllText(source, "second");
        var b = bank.Add(source);
        File.Move(source, source + ".moved");
        var items = new Bank(root + Path.DirectorySeparatorChar).Load();
        Assert(items.Length == 2 && !items.Any(f => f.Name != "a.txt") &&
            File.ReadAllText(items[0].FullName) == "second" && File.ReadAllText(items[1].FullName) == "first",
            "durability or duplicate order");
        bank.Remove(a);
        Assert(!a.Exists && b.Exists && File.Exists(source + ".moved"), "remove");
        try { bank.Remove(new FileInfo(source + ".moved")); throw new Exception("outside removal"); }
        catch (InvalidOperationException) { }
        try { bank.Add(source); throw new Exception("missing file added"); }
        catch (FileNotFoundException) { }
        Parallel.For(0, 30, i => { bank.Add(source + ".moved"); bank.Load(); });
        Assert(bank.Load().Length == 31, "concurrency");

        string folder = Directory.CreateDirectory(Path.Combine(test, "Photos")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "empty"));
        Directory.CreateDirectory(Path.Combine(folder, "nested"));
        File.WriteAllText(Path.Combine(folder, @"nested\one.txt"), "original");
        var saved = bank.Add(folder + Path.DirectorySeparatorChar);
        File.WriteAllText(Path.Combine(folder, @"nested\one.txt"), "changed");
        var loaded = new Bank(root).Load().First();
        Assert((loaded is DirectoryInfo) && loaded.Name == "Photos" &&
            Directory.Exists(Path.Combine(saved.FullName, "empty")) &&
            File.ReadAllText(Path.Combine(loaded.FullName, @"nested\one.txt")) == "original",
            "folder snapshot");
        try { bank.Add(test); throw new Exception("recursive import"); }
        catch (IOException) { }
        try { bank.Remove(new DirectoryInfo(folder)); throw new Exception("outside folder deletion"); }
        catch (InvalidOperationException) { }
        bank.Remove(loaded);
        Assert(!Directory.Exists(saved.FullName) && Directory.Exists(folder), "folder removal");
        Console.WriteLine("PASS folder snapshots, recursion guard and removal");
        Console.WriteLine("PASS copies, read-only originals, duplicate names, persistence, newest-first, removal, missing files and concurrent loads/adds");

        // Desktop unique export naming and atomic clone tests
        Assert(Export.BuildUniqueName("report.pdf", false, 1) == "report.pdf", "unique name 1");
        Assert(Export.BuildUniqueName("report.pdf", false, 2) == "report (2).pdf", "unique name file ext");
        Assert(Export.BuildUniqueName("README", false, 3) == "README (3)", "unique name no ext");
        Assert(Export.BuildUniqueName(".gitignore", false, 2) == ".gitignore (2)", "unique name dotfile");
        Assert(Export.BuildUniqueName("v1.2", true, 2) == "v1.2 (2)", "unique name folder with dot");

        string desktop = Directory.CreateDirectory(Path.Combine(test, "desktop")).FullName;
        string reportSrc = Path.Combine(test, "report.pdf");
        File.WriteAllText(reportSrc, "pdf-v1");
        var bankReport1 = bank.Add(reportSrc);
        File.WriteAllText(reportSrc, "pdf-v2");
        var bankReport2 = bank.Add(reportSrc);
        File.WriteAllText(reportSrc, "pdf-v3");
        var bankReport3 = bank.Add(reportSrc);

        string out1 = Export.CopyUniqueAtomic(bankReport1, desktop);
        bank.Remove(bankReport1);
        string out2 = Export.CopyUniqueAtomic(bankReport2, desktop);
        bank.Remove(bankReport2);
        string out3 = Export.CopyUniqueAtomic(bankReport3, desktop);
        bank.Remove(bankReport3);

        Assert(Path.GetFileName(out1) == "report.pdf" && File.ReadAllText(out1) == "pdf-v1", "desktop drop 1");
        Assert(Path.GetFileName(out2) == "report (2).pdf" && File.ReadAllText(out2) == "pdf-v2", "desktop drop 2");
        Assert(Path.GetFileName(out3) == "report (3).pdf" && File.ReadAllText(out3) == "pdf-v3", "desktop drop 3");
        Assert(!File.Exists(bankReport1.FullName) && !File.Exists(bankReport2.FullName) && !File.Exists(bankReport3.FullName), "bank items removed on desktop success");
        Assert(File.ReadAllText(reportSrc) == "pdf-v3", "original source preserved");

        // Whole folder clone preserving structure (never merging)
        string albumSrc = Directory.CreateDirectory(Path.Combine(test, "Album.v1")).FullName;
        Directory.CreateDirectory(Path.Combine(albumSrc, "empty"));
        File.WriteAllText(Path.Combine(albumSrc, "pic.jpg"), "one");
        var bankAlbum1 = bank.Add(albumSrc);
        File.WriteAllText(Path.Combine(albumSrc, "pic.jpg"), "two");
        var bankAlbum2 = bank.Add(albumSrc);

        string dirOut1 = Export.CopyUniqueAtomic(bankAlbum1, desktop);
        bank.Remove(bankAlbum1);
        string dirOut2 = Export.CopyUniqueAtomic(bankAlbum2, desktop);
        bank.Remove(bankAlbum2);
        Assert(Path.GetFileName(dirOut1) == "Album.v1" && File.ReadAllText(Path.Combine(dirOut1, "pic.jpg")) == "one", "folder drop 1");
        Assert(Path.GetFileName(dirOut2) == "Album.v1 (2)" && File.ReadAllText(Path.Combine(dirOut2, "pic.jpg")) == "two", "folder drop 2");
        Assert(Directory.Exists(Path.Combine(dirOut2, "empty")), "folder empty subdir preserved");

        // Cross-type collision: existing file blocks folder with same name, forcing (2)
        File.WriteAllText(Path.Combine(desktop, "Colliding"), "file");
        Directory.CreateDirectory(Path.Combine(test, "Colliding"));
        var bankColliding = bank.Add(Path.Combine(test, "Colliding"));
        string dirColliding = Export.CopyUniqueAtomic(bankColliding, desktop);
        bank.Remove(bankColliding);
        Assert(Path.GetFileName(dirColliding) == "Colliding (2)" && Directory.Exists(dirColliding), "cross-type collision");

        // Concurrent atomic unique renames (no overwrites or folder merges)
        string raceDir = Directory.CreateDirectory(Path.Combine(test, "raceDesktop")).FullName;
        string raceFile = Path.Combine(test, "shared.txt");
        File.WriteAllText(raceFile, "race");
        var raceEntries = Enumerable.Range(0, 10).Select(i => bank.Add(raceFile)).ToArray();
        var raceOuts = new string[raceEntries.Length];
        Parallel.For(0, raceEntries.Length, i => {
            raceOuts[i] = Export.CopyUniqueAtomic(raceEntries[i], raceDir);
            bank.Remove(raceEntries[i]);
        });
        Assert(raceOuts.Distinct(StringComparer.OrdinalIgnoreCase).Count() == raceEntries.Length, "concurrent file unique rename");
        Assert(Directory.GetDirectories(raceDir, ".filebank-stage-*").Length == 0, "no leftover stage dir");

        // Failure / cancel preservation test
        string keepSrc = Path.Combine(test, "keep.txt");
        File.WriteAllText(keepSrc, "safe");
        var keepEntry = bank.Add(keepSrc);
        try
        {
            Export.CopyUniqueAtomic(keepEntry, Path.Combine(test, "missing-desktop"));
            throw new Exception("expected missing desktop error");
        }
        catch (DirectoryNotFoundException) { }
        keepEntry.Refresh();
        Assert(keepEntry.Exists && bank.Load().Any(x => x.FullName == keepEntry.FullName), "failed export preserves bank item");
        Assert(!Export.IsDesktopBackground(new Point(-99999, -99999)), "offscreen not desktop");

        // Staging removed: direct path in-place logical archive + async read lock guard + restore tests
        string archiveDir = Path.Combine(root, ".archive");
        Assert(!Directory.Exists(Path.Combine(root, ".staging")), "no staging directory created");

        string originalPath = keepEntry.FullName;
        using (var reader = new FileStream(originalPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var archived = bank.Archive(keepEntry);
            Assert(archived.FullName == originalPath, "archive preserves exact path for async reads");
            Assert(File.Exists(originalPath), "archived file stays readable at original path");
            string markerName = Directory.GetParent(originalPath).Name;
            Assert(File.Exists(Path.Combine(archiveDir, markerName)), "archive marker created under .archive");
            Assert(!bank.Load().Any(x => x.FullName == originalPath), "archived hidden from active Load");
            Assert(!new Bank(root).Load().Any(x => x.FullName == originalPath), "archived hidden across reload");
            var archivedList = new Bank(root).LoadArchived();
            Assert(archivedList.Length == 1 && archivedList[0].FullName == originalPath, "LoadArchived shows item at stable path");

            // Active async read lock blocks deletion and preserves marker so item never leaks back to Load
            Assert(!Bank.TryDeleteDirectoryIfUnlocked(Path.GetDirectoryName(originalPath)), "locked archived entry not deleted");
            Assert(bank.ClearArchive() == 0 && File.Exists(Path.Combine(archiveDir, markerName)), "locked archive keeps marker");

            using (var sr = new StreamReader(reader, System.Text.Encoding.UTF8, false, 1024, true))
            {
                Assert(sr.ReadToEnd() == "safe", "async reader finishes reading archived path");
            }

            // Double-archive and active Remove guards
            try { bank.Archive(keepEntry); throw new Exception("double archive allowed"); }
            catch (InvalidOperationException) { }
            try { bank.Remove(keepEntry); throw new Exception("remove archived allowed"); }
            catch (InvalidOperationException) { }

            var restored = bank.Restore(archived);
            Assert(restored.FullName == originalPath, "restore keeps original path");
            Assert(!File.Exists(Path.Combine(archiveDir, markerName)), "restore deletes marker");
            Assert(bank.LoadArchived().Length == 0 && bank.Load().Any(x => x.FullName == originalPath), "restored item back in active bank");
        }

        // Failed restore on unmarked active item
        try { bank.Restore(keepEntry); throw new Exception("restore unmarked allowed"); }
        catch (InvalidOperationException) { }

        // Folder archive & restore path stability
        string arcFolder = Directory.CreateDirectory(Path.Combine(test, "ArcFolder")).FullName;
        File.WriteAllText(Path.Combine(arcFolder, "note.txt"), "folder-data");
        var bankFolder = bank.Add(arcFolder);
        string bankFolderPath = bankFolder.FullName;
        var archivedFolder = bank.Archive(bankFolder);
        Assert(archivedFolder is DirectoryInfo && archivedFolder.FullName == bankFolderPath, "archived folder keeps path");
        Assert(!bank.Load().Any(x => x.FullName == bankFolderPath), "archived folder excluded from Load");
        Assert(bank.LoadArchived().Any(x => x.FullName == bankFolderPath), "archived folder shown in LoadArchived");
        var restoredFolder = bank.Restore(archivedFolder);
        Assert(restoredFolder is DirectoryInfo && restoredFolder.FullName == bankFolderPath &&
            File.ReadAllText(Path.Combine(restoredFolder.FullName, "note.txt")) == "folder-data", "restored folder intact");
        bank.Remove(restoredFolder);

        // Archive collisions: duplicate filenames and archive -> restore -> re-archive
        string dupSrc = Path.Combine(test, "dup.txt");
        File.WriteAllText(dupSrc, "v1");
        var dup1 = bank.Add(dupSrc);
        File.WriteAllText(dupSrc, "v2");
        var dup2 = bank.Add(dupSrc);
        var dupArc1 = bank.Archive(dup1);
        Assert(bank.Load().Count(x => x.Name == "dup.txt") == 1 && bank.LoadArchived().Length == 1, "archive v1 leaves v2 active");
        var dupArc2 = bank.Archive(dup2);
        Assert(bank.Load().Count(x => x.Name == "dup.txt") == 0 && bank.LoadArchived().Length == 2, "both duplicate names archived");
        var dupRest1 = bank.Restore(dupArc1);
        var dupReArc1 = bank.Archive(dupRest1);
        Assert(dupReArc1.FullName == dup1.FullName && bank.LoadArchived().Length == 2, "re-archive same item succeeds");
        bank.ClearArchive();
        Assert(bank.LoadArchived().Length == 0, "ClearArchive purges unlocked entries");

        // Bounded age cleanup with 24h minimum grace period
        var c1 = bank.Add(keepSrc);
        var c2 = bank.Add(keepSrc);
        var c3 = bank.Add(keepSrc);
        var ar1 = bank.Archive(c1);
        var ar2 = bank.Archive(c2);
        var ar3 = bank.Archive(c3);
        Assert(bank.LoadArchived().Length == 3, "three archived items");
        Assert(bank.CleanupArchive(TimeSpan.Zero, 0) == 0 && bank.CleanupArchive(TimeSpan.FromHours(1), 1) == 0,
            "24h minimum grace protects recent archived items");
        Assert(bank.LoadArchived().Length == 3, "all three preserved under 24h grace");

        string m1 = Path.Combine(archiveDir, Directory.GetParent(ar1.FullName).Name);
        string m2 = Path.Combine(archiveDir, Directory.GetParent(ar2.FullName).Name);
        File.SetLastWriteTimeUtc(m1, DateTime.UtcNow.AddHours(-26));
        File.SetLastWriteTimeUtc(m2, DateTime.UtcNow.AddHours(-25));
        int purgedKeep = bank.CleanupArchive(TimeSpan.FromDays(7), 2);
        Assert(purgedKeep == 1 && !File.Exists(ar1.FullName) && !File.Exists(m1), "oldest >24h entry purged by maxKeep");
        Assert(bank.LoadArchived().Length == 2, "remaining two archived items kept");

        File.SetLastWriteTimeUtc(m2, DateTime.UtcNow.AddDays(-8));
        int purgedAge = bank.CleanupArchive(TimeSpan.FromDays(7), 32);
        Assert(purgedAge == 1 && !File.Exists(ar2.FullName) && !File.Exists(m2), "entry >7d purged by maxAge");
        Assert(bank.LoadArchived().Length == 1 && bank.LoadArchived()[0].FullName == ar3.FullName, "recent <24h entry preserved");

        // Marker validation & unmarked entry protection
        File.WriteAllText(Path.Combine(archiveDir, "not-a-tick"), "");
        File.WriteAllText(Path.Combine(archiveDir, "12345"), "");
        File.WriteAllText(Path.Combine(archiveDir, "063900000000000000a"), "");
        File.WriteAllText(Path.Combine(archiveDir, "9999999999999999999"), "");
        Directory.CreateDirectory(Path.Combine(archiveDir, "0639000000000000001"));
        Assert(bank.LoadArchived().Length == 1, "invalid markers ignored by LoadArchived");
        Assert(bank.CleanupArchive(TimeSpan.Zero, 0) == 0, "invalid markers ignored by CleanupArchive");
        keepEntry.Refresh();
        Assert(keepEntry.Exists && bank.Load().Any(x => x.FullName == keepEntry.FullName), "unmarked active entry never deleted");

        // Reparse point safety (junction under bank and marker under .archive)
        string outsideTarget = Directory.CreateDirectory(Path.Combine(test, "outsideTarget")).FullName;
        string outsideSecret = Path.Combine(outsideTarget, "secret.txt");
        File.WriteAllText(outsideSecret, "do-not-delete");
        string junctionTick = "0639000000000000123";
        string junctionPath = Path.Combine(root, junctionTick);
        var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
            "/c mklink /J \"" + junctionPath + "\" \"" + outsideTarget + "\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        mklink.WaitForExit();
        if (mklink.ExitCode == 0 && Directory.Exists(junctionPath))
        {
            string jMarker = Path.Combine(archiveDir, junctionTick);
            File.WriteAllText(jMarker, "");
            File.SetLastWriteTimeUtc(jMarker, DateTime.UtcNow.AddDays(-10));
            Assert(!bank.Load().Any(x => x.FullName.IndexOf("secret.txt", StringComparison.OrdinalIgnoreCase) >= 0), "junction excluded from Load");
            Assert(!bank.LoadArchived().Any(x => x.FullName.IndexOf("secret.txt", StringComparison.OrdinalIgnoreCase) >= 0), "junction excluded from LoadArchived");
            bank.CleanupArchive(TimeSpan.FromDays(1), 0);
            bank.ClearArchive();
            Assert(File.Exists(outsideSecret), "cleanup never follows or deletes reparse point target");
            Directory.Delete(junctionPath, false);
            if (File.Exists(jMarker)) File.Delete(jMarker);
        }

        bank.ClearArchive();
        Assert(bank.LoadArchived().Length == 0, "archive cleared");
        Assert(keepEntry.Exists && bank.Load().Any(x => x.FullName == keepEntry.FullName), "unmarked active entry still intact after ClearArchive");

        Console.WriteLine("PASS desktop duplicates, folder clones, concurrency, failure preservation, path-stable archive, restore, collisions, 24h grace and reparse guard");
    }
}
