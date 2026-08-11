namespace LlamaAgent.Application.Prompts;

public sealed class PromptCatalog
{
    private readonly string _promptDirectory;
    private readonly string _defaultsDirectory;

    public PromptCatalog(string promptDirectory)
    {
        _promptDirectory = Path.GetFullPath(promptDirectory);
        _defaultsDirectory = Path.Combine(_promptDirectory, "defaults");
        Directory.CreateDirectory(_promptDirectory);
        Directory.CreateDirectory(_defaultsDirectory);
        foreach (var source in Directory.EnumerateFiles(_promptDirectory, "*.txt", SearchOption.TopDirectoryOnly))
        {
            var destination = Path.Combine(_defaultsDirectory, Path.GetFileName(source));
            if (!File.Exists(destination))
            {
                File.Copy(source, destination);
            }
        }
    }

    public IReadOnlyList<string> ListPromptFiles()
        => Directory.EnumerateFiles(_promptDirectory, "*.txt", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .Where(name => name is not null)
            .Cast<string>()
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public string Read(string fileName)
        => File.ReadAllText(ResolvePromptPath(fileName));

    public void Write(string fileName, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        var path = ResolvePromptPath(fileName);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, content);
        File.Move(temporary, path, overwrite: true);
    }

    public string RestoreDefault(string fileName)
    {
        var destination = ResolvePromptPath(fileName);
        var source = ResolveDefaultPath(fileName);
        if (!File.Exists(source))
        {
            throw new FileNotFoundException($"Default prompt '{fileName}' was not found.", source);
        }
        File.Copy(source, destination, overwrite: true);
        return File.ReadAllText(destination);
    }

    private string ResolvePromptPath(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        var fullPath = Path.GetFullPath(Path.Combine(_promptDirectory, fileName));
        if (!fullPath.StartsWith(_promptDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Prompt path escapes the configured prompt directory.");
        }
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Prompt file '{fileName}' was not found.", fullPath);
        }
        return fullPath;
    }

    private string ResolveDefaultPath(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        var fullPath = Path.GetFullPath(Path.Combine(_defaultsDirectory, fileName));
        if (!fullPath.StartsWith(_defaultsDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Default prompt path escapes the defaults directory.");
        }
        return fullPath;
    }
}
