namespace AiFAX;

public static class Storage
{
    public static bool Same(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    public static void Validate(Settings config)
    {
        if (!Path.IsPathFullyQualified(config.Folder)) throw new ArgumentException("受信フォルダを絶対パスで指定してください。");
        if (!Path.IsPathFullyQualified(config.DataFolder) || !Path.IsPathFullyQualified(config.ArchiveFolder))
            throw new ArgumentException("解析データとアーカイブの保存先を絶対パスで指定してください。");
        config.Folder = Path.GetFullPath(config.Folder);
        config.DataFolder = Path.GetFullPath(config.DataFolder);
        config.ArchiveFolder = Path.GetFullPath(config.ArchiveFolder);
        if (Same(config.Folder, config.ArchiveFolder))
            throw new ArgumentException("アーカイブには受信フォルダと異なる場所を指定してください。");
        for (var dir = new DirectoryInfo(config.DataFolder); dir != null; dir = dir.Parent)
            if (Same(dir.FullName, config.Folder))
                throw new ArgumentException("解析データは受信フォルダの外に保存してください。");
        if (Same(config.DataFolder, config.ArchiveFolder))
            throw new ArgumentException("解析データとアーカイブは別のフォルダを指定してください。");
    }

    public static string[] Records(string folder) =>
        Directory.EnumerateFiles(folder, "*.json")
            .Where(path => Path.GetFileNameWithoutExtension(path) is { Length: 64 } name && name.All(Uri.IsHexDigit))
            .ToArray();
}
