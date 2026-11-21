using System.Text.Json;

namespace RemoteWorkbench.Services;

public sealed record SavedCommand(Guid Id, string Name, string Text)
{
    public static string? ValidationError(string? name, string? text)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)) return "请输入单行命令名称。";
        if (string.IsNullOrWhiteSpace(text)) return "请输入命令。";
        if (text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            return "命令须为单行，请移除换行、制表符或控制字符。";
        return null;
    }

    public bool Matches(string query) => Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Text.Contains(query, StringComparison.OrdinalIgnoreCase);
}

public sealed class CommandLibrary(StateStore store)
{
    private const string FileName = "commands.json";

    public List<SavedCommand> Load()
    {
        var path = Path.Combine(store.DirectoryPath, FileName);
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var commands = JsonSerializer.Deserialize<List<SavedCommand>>(stream, StateStore.Json);
            var ids = new HashSet<Guid>();
            if (commands is null || commands.Any(c => c is null || c.Id == Guid.Empty || !ids.Add(c.Id) ||
                SavedCommand.ValidationError(c.Name, c.Text) is not null)) throw new JsonException();
            return commands;
        }
        catch (FileNotFoundException) { return []; }
        catch (JsonException error) { throw new IOException($"无法读取命令库，请检查 {path}。", error); }
    }

    public List<SavedCommand> Update(SavedCommand? original, SavedCommand? replacement)
    {
        if (replacement is not null && SavedCommand.ValidationError(replacement.Name, replacement.Text) is { } error)
            throw new ArgumentException(error);
        if ((original is null && replacement is null) || replacement?.Id == Guid.Empty ||
            (original is not null && replacement is not null && replacement.Id != original.Id))
            throw new ArgumentException("命令标识无效。");

        // Reload under the same writer lock so two open workbenches can edit different commands.
        using var writer = new FileStream(Path.Combine(store.DirectoryPath, FileName + ".lock"),
            FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        var commands = Load();
        if (original is null)
        {
            if (commands.Any(c => c.Id == replacement!.Id)) throw new IOException("命令标识已存在，请重新新建。");
            commands.Add(replacement!);
        }
        else
        {
            var index = commands.IndexOf(original);
            if (index < 0) throw new IOException("该命令已在其他窗口修改或删除，请重新打开命令库。");
            if (replacement is null) commands.RemoveAt(index);
            else commands[index] = replacement;
        }
        store.Write(FileName, commands);
        return commands;
    }
}
