using System.Security.Cryptography;
using System.Text;

namespace AiFAX;

public static class Mailbox
{
    public static string Key(FileInfo file) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}"))) + ".json";

    public static FileStream OpenVerified(FaxStore store, string path, string expectedKey, byte[] preview)
    {
        var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            if (!store.Matches(expectedKey, Key(new FileInfo(path))) || !SHA256.HashData(file).SequenceEqual(SHA256.HashData(preview)))
                throw new IOException("原本が変更されています。更新してから再度選択してください。");
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    public static Entry Describe(FileInfo file) => new(Key(file), file.FullName, file.LastWriteTimeUtc.Ticks);

    public static IEnumerable<Entry> Files(string folder, bool skipTemporary = false) =>
        new DirectoryInfo(folder).EnumerateFiles()
            .Where(f => f.Extension.ToLowerInvariant() is ".tif" or ".tiff")
            .Where(f => !skipTemporary || !Path.GetFileNameWithoutExtension(f.Name).EndsWith("_tmp", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.LastWriteTimeUtc).ThenBy(f => f.Name).Select(Describe);

    // Never apply an operation on an old backup to a replacement at the same path.
    public static bool OriginalPresent(FaxStore store, Entry item)
    {
        try { return store.Matches(item.Key, Key(new FileInfo(item.Path))); }
        catch (FileNotFoundException) { return false; }
    }

    public static string Move(Entry item, byte[] preview, string destination, string metadata, bool restore)
    {
        using var store = new FaxStore(metadata);
        bool present = OriginalPresent(store, item);
        if (restore && !present) throw new IOException("アーカイブ原本が変更されています。");
        using var file = present ? OpenVerified(store, item.Path, item.Key, preview) : null;
        if (!present && !store.Bytes(item.Key).SequenceEqual(preview)) throw new IOException("控えが変更されています。");
        Directory.CreateDirectory(destination);
        var target = Path.Combine(destination, Path.GetFileName(item.Path));
        for (int i = 2; File.Exists(target) || Directory.Exists(target); i++)
            target = Path.Combine(destination, $"{Path.GetFileNameWithoutExtension(item.Path)} ({i}){Path.GetExtension(item.Path)}");
        if (present) File.Move(item.Path, target);
        else
        {
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                output.Write(preview);
            File.SetLastWriteTimeUtc(target, new DateTime(item.Ticks, DateTimeKind.Utc));
        }
        try
        {
            store.Remove(item.Key, Describe(new FileInfo(target)), restore ? preview : null);
        }
        catch
        {
            if (present) File.Move(target, item.Path);
            throw;
        }
        return target;
    }
}
