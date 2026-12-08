namespace ManolyWarehouse.Domain.Entities;

/// <summary>A backup of all the app's data (a .zip with an Excel file and the raw data), kept in the app.</summary>
public class BackupFile
{
    public int Id { get; private set; }
    public DateTime CreatedAt { get; private set; }
    /// <summary>"auto" (every evening) or "manual" (someone pressed the button).</summary>
    public string Kind { get; private set; } = "auto";
    public string FileName { get; private set; } = default!;
    public byte[] Content { get; private set; } = Array.Empty<byte>();
    public int SizeBytes { get; private set; }
    public string? CreatedBy { get; private set; }

    private BackupFile() { }

    public static BackupFile Create(string kind, string fileName, byte[] content, string? createdBy) => new()
    {
        CreatedAt = DateTime.UtcNow, Kind = kind, FileName = fileName, Content = content, SizeBytes = content.Length, CreatedBy = createdBy
    };
}

/// <summary>A setting kept in the database and changed from the app (e.g. who gets the evening email).</summary>
public class AppSetting
{
    public string Key { get; private set; } = default!;
    public string? Value { get; private set; }
    public DateTime UpdatedAt { get; private set; }

    private AppSetting() { }
    public static AppSetting Create(string key, string? value) => new() { Key = key, Value = value, UpdatedAt = DateTime.UtcNow };
    public void Set(string? value) { Value = value; UpdatedAt = DateTime.UtcNow; }
}
