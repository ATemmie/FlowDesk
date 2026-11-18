using System.Text.Json;

namespace Flow.Core;

public sealed record AppLimit(string Path, long Download, long Upload)
{
    public const long MaxRate = 1L << 40;
    public AppLimit Validate()
    {
        if (string.IsNullOrWhiteSpace(Path) || !System.IO.Path.IsPathFullyQualified(Path))
            throw new ArgumentException("请选择有效的程序文件。");
        if (Download is < 0 or > MaxRate || Upload is < 0 or > MaxRate)
            throw new ArgumentOutOfRangeException(nameof(Download), "上限超出支持范围。");
        return this;
    }
}

public sealed class TrafficCounter
{
    long download, upload;
    public void Add(bool upload, int count)
    {
        if (upload) Interlocked.Add(ref this.upload, count);
        else Interlocked.Add(ref download, count);
    }
    public (long Download, long Upload) Read() => (Interlocked.Read(ref download), Interlocked.Read(ref upload));
}

public sealed class RuleFile(string path)
{
    public Dictionary<string,AppLimit> Load()
    {
        var result = new Dictionary<string,AppLimit>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return result;
        foreach (var rule in JsonSerializer.Deserialize<AppLimit[]>(File.ReadAllBytes(path)) ?? throw new InvalidDataException("规则文件为空。"))
            result[rule.Validate().Path] = rule;
        return result;
    }
    public void Save(IEnumerable<AppLimit> limits)
    {
        var entries = limits.Select(r => r.Validate()).ToArray();
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, entries, new JsonSerializerOptions { WriteIndented = true });
                output.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }
}
