namespace ICC.CE.ENBX.Wps.Models;

public sealed record WpsGroup(string Id, string Name);

public sealed record WpsFileItem(string Id, string GroupId, string ParentId, string Name, bool IsFolder,
    long Size, long ModifiedTime, string Version)
{
    public string Kind => IsFolder ? "文件夹" : System.IO.Path.GetExtension(Name).TrimStart('.').ToUpperInvariant();
    public string DisplaySize => IsFolder ? "" : Size >= 1024 * 1024 ? $"{Size / 1048576d:F1} MB" : $"{Size / 1024d:F1} KB";
    public string DisplayTime
    {
        get
        {
            try { return DateTimeOffset.FromUnixTimeSeconds(ModifiedTime).LocalDateTime.ToString("yyyy-MM-dd HH:mm"); }
            catch (ArgumentOutOfRangeException) { return ""; }
        }
    }
}
