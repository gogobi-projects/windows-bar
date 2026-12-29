using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

class Test
{
    static void Main()
    {
        string test = Directory.CreateDirectory("work/test-" + Guid.NewGuid().ToString("N")).FullName;
        string root = Path.Combine(test, "bank");
        var bank = new Bank(root);
        var source = Path.Combine(test, "a.txt");
        File.WriteAllText(source,"first");
        File.SetAttributes(source, FileAttributes.ReadOnly);
        var a = bank.Add(source);
        if (!new FileInfo(source).IsReadOnly) throw new Exception("source modified");
        File.SetAttributes(source, FileAttributes.Normal);
        File.WriteAllText(source,"second");
        var b = bank.Add(source);
        File.Move(source,source + ".moved");
        var items = new Bank(root + Path.DirectorySeparatorChar).Load();
        if (items.Length!=2 || items.Any(f=>f.Name!="a.txt") ||
            File.ReadAllText(items[0].FullName)!="second" || File.ReadAllText(items[1].FullName)!="first")
            throw new Exception("durability or duplicate order");
        bank.Remove(a);
        if (a.Exists || !b.Exists || !File.Exists(source+".moved")) throw new Exception("remove");
        try { bank.Remove(new FileInfo(source+".moved")); throw new Exception("outside removal"); }
        catch(InvalidOperationException) {}
        try { bank.Add(source); throw new Exception("missing file added"); }
        catch(FileNotFoundException) {}
        Parallel.For(0,30,i=>{bank.Add(source+".moved"); bank.Load();});
        if (bank.Load().Length!=31) throw new Exception("concurrency");
        string folder = Directory.CreateDirectory(Path.Combine(test,"Photos")).FullName;
        Directory.CreateDirectory(Path.Combine(folder,"empty"));
        Directory.CreateDirectory(Path.Combine(folder,"nested"));
        File.WriteAllText(Path.Combine(folder,@"nested\one.txt"),"original");
        var saved = bank.Add(folder + Path.DirectorySeparatorChar);
        File.WriteAllText(Path.Combine(folder,@"nested\one.txt"),"changed");
        var loaded = new Bank(root).Load().First();
        if (!(loaded is DirectoryInfo) || loaded.Name!="Photos" ||
            !Directory.Exists(Path.Combine(saved.FullName,"empty")) ||
            File.ReadAllText(Path.Combine(loaded.FullName,@"nested\one.txt"))!="original")
            throw new Exception("folder snapshot");
        try { bank.Add(test); throw new Exception("recursive import"); }
        catch(IOException) {}
        try { bank.Remove(new DirectoryInfo(folder)); throw new Exception("outside folder deletion"); }
        catch(InvalidOperationException) {}
        bank.Remove(loaded);
        if (Directory.Exists(saved.FullName) || !Directory.Exists(folder)) throw new Exception("folder removal");
        Console.WriteLine("PASS folder snapshots, recursion guard and removal");
        Console.WriteLine("PASS copies, read-only originals, duplicate names, persistence, newest-first, removal, missing files and concurrent loads/adds");
    }
}

