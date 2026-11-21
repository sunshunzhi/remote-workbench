namespace RemoteWorkbench.Services;

public sealed record WorkspaceLayout(List<SessionLayout> Sessions, string? SelectedSessionId,
    FilePaneLayout Left, FilePaneLayout Right, bool VisitedFiles);

public sealed record SessionLayout(string Id, Guid HostId, string FileSessionKey, string? Alias,
    int FontSize, bool? LightTheme, bool PasteWithCtrlV, bool OfferedFileTab);

public sealed record FilePaneLayout(List<FileTabLayout> Tabs, int SelectedIndex);

public enum FileSortField { Name, Modified, Size, Permissions }

public sealed record FileTabLayout(string? SessionKey, List<string> History, int HistoryIndex,
    string Filter, bool FilterOpen, bool ShowHidden, FileSortField SortBy = FileSortField.Name, bool SortDescending = false);
