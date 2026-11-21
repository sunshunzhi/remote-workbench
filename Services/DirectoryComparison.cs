namespace RemoteWorkbench.Services;

public sealed record ComparedEntry(string Name, FileEntry? Left, FileEntry? Right, string Status, bool Different)
{
    public string LeftInfo => Describe(Left);
    public string RightInfo => Describe(Right);
    private static string Describe(FileEntry? file) => file switch
    {
        null => "—", { Link: true } => "符号链接", { Special: true } => "特殊文件", { Directory: true } => "目录",
        _ => $"{file.Size:N0} B · {file.Modified.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
    };

    public static List<ComparedEntry> Compare(IReadOnlyList<FileEntry> left, IReadOnlyList<FileEntry> right, bool remote)
    {
        var a = left.ToDictionary(e => e.Name, StringComparer.Ordinal);
        var b = right.ToDictionary(e => e.Name, StringComparer.Ordinal);
        var result = new List<ComparedEntry>();
        var precision = remote ? TimeSpan.TicksPerSecond : 1;
        foreach (var name in a.Keys.Union(b.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var l = a.GetValueOrDefault(name);
            var r = b.GetValueOrDefault(name);
            string status;
            if (l is null) status = "仅右侧";
            else if (r is null) status = "仅左侧";
            else if (l.Directory != r.Directory || l.Link != r.Link || l.Special != r.Special) status = "类型不同";
            else if (l.Link || l.Special) status = "特殊项目未比较";
            else if (l.Directory) status = "同名目录";
            else
            {
                var time = (l.Modified.Ticks / precision).CompareTo(r.Modified.Ticks / precision);
                status = time > 0 ? "左侧较新" : time < 0 ? "右侧较新" : l.Size != r.Size ? "大小不同" : "属性相同";
            }
            result.Add(new(name, l, r, status, status is not ("同名目录" or "属性相同" or "特殊项目未比较")));
        }
        return result;
    }
}
